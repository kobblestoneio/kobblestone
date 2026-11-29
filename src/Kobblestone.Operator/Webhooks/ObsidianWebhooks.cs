using System.Text.Json;

using k8s.Models;

using Kobblestone.Operator.Conditions;
using Kobblestone.Operator.Constants;
using Kobblestone.Operator.Entities.V1Alpha1;
using Kobblestone.Operator.Utils;

using KubeOps.Abstractions.Rbac;
using KubeOps.KubernetesClient;

namespace Kobblestone.Operator.Webhooks;

/// <summary>
/// Webhooks of the <a href="https://github.com/kobblestoneio/obsidian">Obsidian</a> instances Kobblestone runs
/// (<see cref="ObsidianConfig"/>), for `autoSleep.mode: Hibernate`:
/// <list type="bullet">
/// <item>the proxy sidecar of a `Server` sends <c>route.idle</c> when the server had no players for
/// `autoSleep.timeoutSeconds`: the server hibernates;</item>
/// <item>a `Router` sends <c>route.wake</c> when a player joins a hibernating server: the server wakes up, while the
/// router holds the player.</item>
/// </list>
/// Both only request the change with an annotation; the ServerController decides and records it in the `Hibernating`
/// condition. Requests that don't apply (other modes, a stopped server, a server that is already in the requested
/// state) are ignored, so repeated events are harmless.
/// </summary>
[EntityRbac(typeof(V1Alpha1Server), Verbs = RbacVerb.Get | RbacVerb.Update)]
[EntityRbac(typeof(V1Alpha1Route), Verbs = RbacVerb.List)]
public static class ObsidianWebhooks
{
    private const string LogCategory = "Kobblestone.Operator.Webhooks.ObsidianWebhooks";

    public static void MapObsidianWebhooks(this WebApplication app)
    {
        app.MapPost("/webhooks/obsidian/servers/{serverNamespace}/{serverName}", ServerIdle);
        app.MapPost("/webhooks/obsidian/routers/{routerNamespace}/{routerName}", RouterWake);
    }

    private static async Task<IResult> ServerIdle(string serverNamespace, string serverName, JsonElement body,
        IKubernetesClient client, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var log = loggers.CreateLogger(LogCategory);

        if (Event(body) is not "route.idle")
        {
            return Results.NoContent();
        }

        var server = await client.GetAsync<V1Alpha1Server>(serverName, serverNamespace, cancellationToken)
            .ConfigureAwait(false);

        var ignored = server switch
        {
            null => "it does not exist",
            not { Spec: { AutoSleep.Mode: AutoSleepMode.Hibernate, State: not ServerState.Stopped } } =>
                "it does not use autoSleep.mode: Hibernate, or is stopped",
            _ when server.HasCondition(ServerConditions.Hibernating) => "it is hibernating already",
            _ when server.GetAnnotation(ServerAnnotations.Hibernate) is "true" => "hibernation is requested already",
            _ => null,
        };

        if (ignored is not null || server is null)
        {
            log.LogDebug("Ignoring route.idle for Server {Namespace}/{Name}: {Reason}", serverNamespace, serverName,
                ignored);

            return Results.NoContent();
        }

        server.SetAnnotation(ServerAnnotations.Hibernate, "true");
        await client.UpdateAsync(server, cancellationToken).ConfigureAwait(false);
        log.LogInformation("Server {Namespace}/{Name} had no players: hibernating it", serverNamespace, serverName);

        return Results.NoContent();
    }

    private static async Task<IResult> RouterWake(string routerNamespace, string routerName, JsonElement body,
        IKubernetesClient client, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var log = loggers.CreateLogger(LogCategory);

        if (Event(body) is not "route.wake"
            || !body.TryGetProperty("route", out var route)
            || !route.TryGetProperty("hostname", out var hostnameProperty)
            || hostnameProperty.GetString() is not { Length: > 0 } hostname)
        {
            return Results.NoContent();
        }

        // The Route the router routed the player with: one of its Routes, accepted with this hostname.
        var routes = await client.ListAsync<V1Alpha1Route>(routerNamespace,
                fieldSelector: SelectableFields.EqualTo(SelectableFields.ParentRouterName, routerName),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var match = routes.FirstOrDefault(r =>
            string.Equals(r.Status.Hostname, hostname, StringComparison.OrdinalIgnoreCase)
            && r.Status.RouterName == routerName);

        if (match is not { Spec.BackendRef: { Kind: null or "Server" } backendRef })
        {
            log.LogDebug("Ignoring route.wake for {Hostname} on Router {Namespace}/{Name}: no Route to a Server",
                hostname, routerNamespace, routerName);

            return Results.NoContent();
        }

        var serverNamespace = backendRef.Namespace ?? match.Namespace();
        var server = await client.GetAsync<V1Alpha1Server>(backendRef.Name, serverNamespace, cancellationToken)
            .ConfigureAwait(false);

        var ignored = server switch
        {
            null => "it does not exist",
            not { Spec.AutoSleep.Mode: AutoSleepMode.Hibernate } => "it does not use autoSleep.mode: Hibernate",
            _ when !server.HasCondition(ServerConditions.Hibernating) => "it is not hibernating",
            _ when server.GetAnnotation(ServerAnnotations.WakeUp) is "true" => "a wake-up is requested already",
            _ => null,
        };

        if (ignored is not null || server is null)
        {
            log.LogDebug("Ignoring route.wake for Server {Namespace}/{Name}: {Reason}", serverNamespace,
                backendRef.Name, ignored);

            return Results.NoContent();
        }

        server.SetAnnotation(ServerAnnotations.WakeUp, "true");
        await client.UpdateAsync(server, cancellationToken).ConfigureAwait(false);
        log.LogInformation("A player joins Server {Namespace}/{Name} through Router {RouterNamespace}/{Router}: " +
                           "waking it", serverNamespace, backendRef.Name, routerNamespace, routerName);

        return Results.NoContent();
    }

    private static string? Event(JsonElement body) =>
        body.ValueKind is JsonValueKind.Object && body.TryGetProperty("event", out var e) ? e.GetString() : null;
}
