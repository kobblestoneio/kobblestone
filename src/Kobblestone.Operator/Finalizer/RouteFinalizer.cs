using Kobblestone.Operator.Entities.V1Alpha1;

using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Finalizer;

namespace Kobblestone.Operator.Finalizer;

/// <summary>
/// Kobblestone before 0.5 attached this finalizer to every `Route`, to remove the route from mc-router when the Route
/// was deleted. Routers read their Routes themselves now, so there is nothing to clean up, and it is no longer
/// attached; it stays registered so that existing Routes carrying it can still be deleted.
/// </summary>
public sealed class RouteFinalizer : IEntityFinalizer<V1Alpha1Route>
{
    public Task<ReconciliationResult<V1Alpha1Route>> FinalizeAsync(V1Alpha1Route entity,
        CancellationToken cancellationToken) =>
        Task.FromResult(ReconciliationResult<V1Alpha1Route>.Success(entity));
}
