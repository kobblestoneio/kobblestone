using k8s.Models;

using Kobblestone.Operator.Constants;
using Kobblestone.Operator.Entities.V1Alpha1;
using Kobblestone.Operator.Utils;

using KubeOps.Abstractions.Events;
using KubeOps.Abstractions.Rbac;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;

namespace Kobblestone.Operator.Controller;

/// <summary>
/// Accepts `Route`s for their `Router` and resolves their backend into the status. The router Pods (Obsidian's
/// kobblestone provider) read the Routes and route <c>status.hostname</c> to <c>status.backend</c>, so nothing is
/// registered on the Pods: a Route without both is not routed.
/// </summary>
[EntityRbac(typeof(V1Alpha1Route), Verbs = RbacVerb.Watch | RbacVerb.Get | RbacVerb.List | RbacVerb.Update)]
[EntityRbac(typeof(V1Alpha1Server), Verbs = RbacVerb.Get)]
[EntityRbac(typeof(V1Alpha1Router), Verbs = RbacVerb.Get)]
[EntityRbac(typeof(V1Alpha1Network), Verbs = RbacVerb.Get)]
public sealed class RouteController(
    IKubernetesClient client,
    EventPublisher emitEvent) : IEntityController<V1Alpha1Route>
{
    private const string AcceptedCondition = "Accepted";

    /// <summary>Written by earlier versions, which registered routes on mc-router.</summary>
    private const string RegisteredCondition = "Registered";

    /// <summary>How long a joining player waits for a hibernating server.</summary>
    private const string WakeHold = "25s";

    public async Task<ReconciliationResult<V1Alpha1Route>> ReconcileAsync(V1Alpha1Route entity,
        CancellationToken cancellationToken)
    {
        var before = EntityQueueExtensions.Snapshot(entity.Status);
        var routerName = entity.Spec.ParentRef.Name;
        TimeSpan? retry = null;

        var router = await client.GetAsync<V1Alpha1Router>(routerName, entity.Namespace(), cancellationToken)
            .ConfigureAwait(false);

        if (router is null)
        {
            await Reject(entity, "RouterNotFound", $"Router {routerName} not found.", cancellationToken)
                .ConfigureAwait(false);
            retry = TimeSpan.FromSeconds(10);
        }
        else if (!WildcardUtils.IsAllowedHost(router.Spec.Hostnames ?? [], entity.Spec.Hostname))
        {
            await Reject(entity, "HostnameNotAccepted",
                $"Hostname {entity.Spec.Hostname} is not accepted by router {routerName}.", cancellationToken)
                .ConfigureAwait(false);
            retry = TimeSpan.FromSeconds(30);
        }
        else if (await ResolveBackendAsync(entity, cancellationToken).ConfigureAwait(false) is not
                 { } backend)
        {
            await Reject(entity, "BackendNotFound",
                $"Backend {entity.Spec.BackendRef.Kind ?? "Server"} {entity.Spec.BackendRef.Name} was not found.",
                cancellationToken).ConfigureAwait(false);
            retry = TimeSpan.FromSeconds(10);
        }
        else
        {
            entity.Status.RouterName = router.Name();
            entity.Status.Hostname = entity.Spec.Hostname;
            entity.Status.Backend = backend.Address;
            entity.Status.Wake = backend.Hibernates ? new V1Alpha1Route.V1Alpha1RouteWake { Hold = WakeHold } : null;
            SetAccepted(entity, true, "Accepted", $"Routed by router {router.Name()}.");
        }

        if (EntityQueueExtensions.Snapshot(entity.Status) != before)
        {
            entity = await client.UpdateStatusAsync(entity, cancellationToken).ConfigureAwait(false);
        }

        return retry is { } delay
            ? ReconciliationResult<V1Alpha1Route>.Success(entity, delay)
            : ReconciliationResult<V1Alpha1Route>.Success(entity);
    }

    /// <summary>
    /// Stops routing the Route: the router only routes Routes with a hostname and backend in their status.
    /// </summary>
    private async Task Reject(V1Alpha1Route route, string reason, string message, CancellationToken cancellationToken)
    {
        if (route.Status.Conditions.FirstOrDefault(c => c.Type == AcceptedCondition) is not
            { Status: "False" } previous || previous.Reason != reason)
        {
            await emitEvent(route, reason, message, EventType.Warning, cancellationToken).ConfigureAwait(false);
        }

        route.Status.RouterName = null;
        route.Status.Hostname = null;
        route.Status.Backend = null;
        route.Status.Wake = null;
        SetAccepted(route, false, reason, message);
    }

    private static void SetAccepted(V1Alpha1Route route, bool accepted, string reason, string message)
    {
        var status = accepted ? "True" : "False";
        var conditions = route.Status.Conditions;

        foreach (var obsolete in conditions.Where(c => c.Type == RegisteredCondition).ToList())
        {
            conditions.Remove(obsolete);
        }

        var condition = conditions.FirstOrDefault(c => c.Type == AcceptedCondition);

        if (condition is null)
        {
            condition = new V1Condition { Type = AcceptedCondition };
            conditions.Add(condition);
        }

        if (condition.Status != status)
        {
            condition.LastTransitionTime = DateTime.UtcNow;
        }

        condition.Status = status;
        condition.Reason = reason;
        condition.Message = message;
        condition.ObservedGeneration = route.Generation();
    }

    private sealed record Backend(string Address, bool Hibernates);

    private async Task<Backend?> ResolveBackendAsync(V1Alpha1Route route, CancellationToken cancellationToken)
    {
        var backendRef = route.Spec.BackendRef;
        var ns = backendRef.Namespace ?? route.Namespace();

        switch (backendRef.Kind)
        {
            case null or "Server":
            {
                var server = await client.GetAsync<V1Alpha1Server>(backendRef.Name, ns, cancellationToken)
                    .ConfigureAwait(false);

                return server is null
                    ? null
                    : new Backend(Address(server.Name(), server.Namespace(), server.Spec.Service?.Port),
                        server.Spec.AutoSleep?.Mode is AutoSleepMode.Hibernate);
            }
            case "Network":
            {
                var network = await client.GetAsync<V1Alpha1Network>(backendRef.Name, ns, cancellationToken)
                    .ConfigureAwait(false);

                return network is null
                    ? null
                    : new Backend(Address(network.Name(), network.Namespace(), network.Spec.Service?.Port), false);
            }
            case "Router":
            {
                var router = await client.GetAsync<V1Alpha1Router>(backendRef.Name, ns, cancellationToken)
                    .ConfigureAwait(false);

                return router is null
                    ? null
                    : new Backend(Address(router.Name(), router.Namespace(), router.Spec.Service?.Port), false);
            }
            case "Service":
                return new Backend(Address(backendRef.Name, ns, backendRef.Port), false);
            default:
                return null;
        }
    }

    private static string Address(string name, string ns, int? port) =>
        $"{ServiceExtensions.ServiceDnsName(name, ns)}:{port ?? MinecraftConstants.DefaultMinecraftPort}";

    public Task<ReconciliationResult<V1Alpha1Route>> DeletedAsync(V1Alpha1Route entity,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(ReconciliationResult<V1Alpha1Route>.Success(entity));
    }
}
