using k8s.Models;

using System.Text.Json;
using System.Text.Json.Nodes;

using Kobblestone.Operator.Entities.V1Alpha1;

namespace Kobblestone.Operator.Utils;

/// <summary>
/// Configuration of the <a href="https://github.com/kobblestoneio/obsidian">Obsidian</a> instances Kobblestone runs:
/// the router of a `Router` and the proxy sidecar of a `Server`. Both read a providers config and a provider document
/// from a ConfigMap mounted at <see cref="MountPath"/>. The providers config is read once at startup; the document is
/// read again when it changes, so routes, sleep settings and webhooks change without restarting the Pod.
/// </summary>
public static class ObsidianConfig
{
    public const string MountPath = "/etc/obsidian";

    public const string ProvidersFile = "providers.json";

    public const string DocumentFile = "routes.json";

    /// <summary>
    /// The server container listens here; the sidecar forwards players to it. An address, not <c>localhost</c>: Obsidian
    /// resolves backend names through DNS, which does not read <c>/etc/hosts</c>.
    /// </summary>
    public const string ServerBackend = "127.0.0.1:25566";

    /// <summary>Port of Obsidian's REST API, `/healthz` and `/metrics`.</summary>
    public const int ApiPort = 8080;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>
    /// Base URL of the operator's HTTP endpoints, which Obsidian sends its webhooks to.
    /// <c>Operator:WebhookBaseUrl</c> (env <c>Operator__WebhookBaseUrl</c>) sets it; the default is the Service of the
    /// Helm chart's default release, <c>kobblestone</c> in the operator's namespace.
    /// </summary>
    public static string WebhookBaseUrl(IConfiguration configuration)
    {
        if (configuration["Operator:WebhookBaseUrl"] is { Length: > 0 } url)
        {
            return url.TrimEnd('/');
        }

        var ns = Environment.GetEnvironmentVariable("POD_NAMESPACE") is { Length: > 0 } podNamespace
            ? podNamespace
            : "kobblestone-system";

        return $"http://{ServiceExtensions.ServiceDnsName("kobblestone", ns)}";
    }

    /// <summary>
    /// Providers of a `Router`: its `Route`s first, then its static routes. A `Route` wins over a static route with
    /// the same hostname, as it did with mc-router, where routes from the API replaced the static mapping. There is no
    /// <c>api</c> provider, so the router's REST API is read-only.
    /// </summary>
    public static string RouterProviders(V1Alpha1Router router) => Serialize(new JsonObject
    {
        ["providers"] = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "routes",
                ["type"] = "kobblestone",
                ["kobblestone"] = new JsonObject { ["router"] = router.Name() },
            },
            FileProvider("static"),
        },
    });

    /// <summary>
    /// The static routes of a `Router`, and the webhook that asks the operator to wake hibernating servers.
    /// </summary>
    public static string RouterDocument(V1Alpha1Router router, string webhookBaseUrl)
    {
        var routes = new JsonObject();

        foreach (var route in router.Spec.StaticRoutes ?? [])
        {
            routes[route.Hostname] = route.Backend;
        }

        return Serialize(new JsonObject
        {
            ["routes"] = routes,
            ["webhooks"] = new JsonArray
            {
                Webhook($"{webhookBaseUrl}/webhooks/obsidian/routers/{router.Namespace()}/{router.Name()}",
                    "route.wake"),
            },
        });
    }

    /// <summary>The sidecar of a `Server` only has its document.</summary>
    public static string SidecarProviders() => Serialize(new JsonObject
    {
        ["providers"] = new JsonArray { FileProvider("server") },
    });

    /// <summary>
    /// The sidecar routes everyone to the server. With `autoSleep.mode: Hibernate` it reports an empty server to the
    /// operator, which then hibernates it.
    /// </summary>
    public static string SidecarDocument(V1Alpha1Server server, string webhookBaseUrl)
    {
        var defaultRoute = new JsonObject { ["backend"] = ServerBackend };
        var doc = new JsonObject { ["default"] = defaultRoute };

        if (server.Spec.AutoSleep?.Mode is AutoSleepMode.Hibernate)
        {
            defaultRoute["sleep"] = new JsonObject { ["after"] = $"{server.Spec.AutoSleep.TimeoutSeconds ?? 60}s" };
            doc["webhooks"] = new JsonArray
            {
                Webhook($"{webhookBaseUrl}/webhooks/obsidian/servers/{server.Namespace()}/{server.Name()}",
                    "route.idle"),
            };
        }

        return Serialize(doc);
    }

    private static JsonObject FileProvider(string name) => new()
    {
        ["name"] = name,
        ["type"] = "file",
        ["file"] = new JsonObject { ["path"] = $"{MountPath}/{DocumentFile}" },
    };

    private static JsonObject Webhook(string url, string @event) => new()
    {
        ["id"] = "kobblestone",
        ["url"] = url,
        ["events"] = new JsonArray { @event },
    };

    private static string Serialize(JsonNode node) => node.ToJsonString(Json) + "\n";
}
