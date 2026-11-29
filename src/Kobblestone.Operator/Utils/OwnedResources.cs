using k8s;
using k8s.Models;

using KubeOps.Abstractions.Entities;
using KubeOps.KubernetesClient;

namespace Kobblestone.Operator.Utils;

public static class OwnedResources
{
    /// <summary>
    /// Creates or updates the object <paramref name="name"/> owned by <paramref name="owner"/>. An existing object
    /// with that name that the owner does not own is neither changed nor taken over: the result is <c>null</c> then.
    /// </summary>
    public static async Task<T?> EnsureOwnedAsync<T>(
        this IKubernetesClient client,
        IKubernetesObject<V1ObjectMeta> owner,
        string name,
        Func<T> create,
        Action<T> apply,
        CancellationToken cancellationToken)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var existing = await client.GetAsync<T>(name, owner.Namespace(), cancellationToken).ConfigureAwait(false);

        if (existing is not null && existing.GetOwnerReference(owner) is null)
        {
            return null;
        }

        var obj = existing ?? create();
        obj.Metadata ??= new V1ObjectMeta();
        obj.Metadata.Name = name;
        obj.Metadata.NamespaceProperty = owner.Namespace();
        apply(obj);
        obj.WithOwnerReference(owner);

        return existing is null
            ? await client.CreateAsync(obj, cancellationToken).ConfigureAwait(false)
            : await client.UpdateAsync(obj, cancellationToken).ConfigureAwait(false);
    }
}
