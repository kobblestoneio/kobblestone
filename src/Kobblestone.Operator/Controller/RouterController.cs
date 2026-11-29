using k8s.Models;

using Kobblestone.Operator.Constants;
using Kobblestone.Operator.Entities.V1Alpha1;
using Kobblestone.Operator.Utils;

using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Events;
using KubeOps.Abstractions.Rbac;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;

using KubernetesCRDModelGen.Models.gateway.networking.k8s.io;

namespace Kobblestone.Operator.Controller;

[EntityRbac(typeof(V1Alpha1Router), Verbs = RbacVerb.Watch | RbacVerb.Get | RbacVerb.Update)]
[GenericRbac(Groups = [V1TCPRoute.KubeGroup], Resources = [V1TCPRoute.KubePluralName],
    Verbs = RbacVerb.Get | RbacVerb.Create | RbacVerb.Update | RbacVerb.Delete)]
[GenericRbac(Groups = [V1Service.KubeGroup], Resources = [V1Service.KubePluralName],
    Verbs = RbacVerb.Get | RbacVerb.Create | RbacVerb.Update)]
[GenericRbac(Groups = [V1Deployment.KubeGroup], Resources = [V1Deployment.KubePluralName],
    Verbs = RbacVerb.Get | RbacVerb.Create | RbacVerb.Update)]
// Each Router gets a ServiceAccount allowed to read the Routes (Obsidian's kobblestone provider) and a ConfigMap with
// Obsidian's configuration.
[GenericRbac(Groups = [V1ServiceAccount.KubeGroup], Resources = [V1ServiceAccount.KubePluralName, V1ConfigMap.KubePluralName],
    Verbs = RbacVerb.Get | RbacVerb.Create | RbacVerb.Update)]
[GenericRbac(Groups = [V1Role.KubeGroup], Resources = [V1Role.KubePluralName, V1RoleBinding.KubePluralName],
    Verbs = RbacVerb.Get | RbacVerb.Create | RbacVerb.Update)]
// The operator can only grant what it holds itself.
[EntityRbac(typeof(V1Alpha1Route), Verbs = RbacVerb.Get | RbacVerb.List | RbacVerb.Watch)]
public sealed class RouterController(
    IKubernetesClient client,
    IConfiguration configuration,
    EventPublisher emitEvent) : IEntityController<V1Alpha1Router>
{
    public async Task<ReconciliationResult<V1Alpha1Router>> ReconcileAsync(V1Alpha1Router entity,
        CancellationToken cancellationToken)
    {
        var service = await EnsureServiceAsync(entity, cancellationToken).ConfigureAwait(false);

        await EnsureTcpRouteAsync(entity, cancellationToken).ConfigureAwait(false);

        if (await EnsureObsidianAsync(entity, cancellationToken).ConfigureAwait(false) is { } conflict)
        {
            await emitEvent(entity, "ResourceConflict", conflict, EventType.Warning, cancellationToken)
                .ConfigureAwait(false);

            return ReconciliationResult<V1Alpha1Router>.Success(entity, TimeSpan.FromSeconds(30));
        }

        var deploy = await EnsureDeploymentAsync(entity, cancellationToken).ConfigureAwait(false);

        // The RouterServiceController queues this router whenever the Service changes, e.g. when its load balancer
        // got an external IP.
        entity.Status.Address = service.GetAddress();

        // The RouterDeploymentController queues this router whenever the Deployment changes.
        entity.Status.Replicas = deploy.Status?.Replicas ?? 0;
        entity.Status.ReadyReplicas = deploy.Status?.ReadyReplicas ?? 0;

        entity = await client.UpdateStatusAsync(entity, cancellationToken).ConfigureAwait(false);

        return ReconciliationResult<V1Alpha1Router>.Success(entity);
    }

    public Task<ReconciliationResult<V1Alpha1Router>> DeletedAsync(V1Alpha1Router entity,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(ReconciliationResult<V1Alpha1Router>.Success(entity));
    }

    private async Task<V1Service> EnsureServiceAsync(V1Alpha1Router router, CancellationToken cancellationToken)
    {
        var service = await client.GetAsync<V1Service>(router.Name(), router.Namespace(), cancellationToken)
            .ConfigureAwait(false);

        if (service is null)
        {
            service = new V1Service { Metadata = new V1ObjectMeta(), Spec = new V1ServiceSpec() };

            ApplyService(service, router);

            service = await client.CreateAsync(service, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ApplyService(service, router);

            service = await client.UpdateAsync(service, cancellationToken).ConfigureAwait(false);
        }

        return service;
    }

    private async Task<V1TCPRoute?> EnsureTcpRouteAsync(V1Alpha1Router router, CancellationToken cancellationToken)
    {
        if (router.Spec.TcpRoute is null && router.Status.TcpRoute is true)
        {
            var existingRoute = await client
                .GetAsync<V1TCPRoute>(router.Name(), router.Namespace(), cancellationToken).ConfigureAwait(false);

            if (existingRoute is null)
            {
                return null;
            }

            await client.DeleteAsync(existingRoute, cancellationToken).ConfigureAwait(false);

            router.Status.TcpRoute = null;

            return null;
        }

        if (router.Spec.TcpRoute is null)
        {
            return null;
        }

        var route = await client.GetAsync<V1TCPRoute>(router.Name(), router.Namespace(), cancellationToken)
            .ConfigureAwait(false);

        if (route is null)
        {
            route = new V1TCPRoute { Metadata = new V1ObjectMeta(), Spec = new V1TCPRouteSpec { Rules = [] } };

            ApplyTcpRoute(route, router);

            route = await client.CreateAsync(route, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ApplyTcpRoute(route, router);

            route = await client.UpdateAsync(route, cancellationToken).ConfigureAwait(false);
        }

        router.Status.TcpRoute = true;

        return route;
    }

    /// <summary>
    /// The ServiceAccount, Role and RoleBinding that let the router Pods read the Router's `Route`s, and the ConfigMap
    /// with Obsidian's configuration. Returns a message when one of them exists but belongs to someone else.
    /// </summary>
    private async Task<string?> EnsureObsidianAsync(V1Alpha1Router router, CancellationToken cancellationToken)
    {
        var name = ObsidianName(router);

        var account = await client.EnsureOwnedAsync<V1ServiceAccount>(router, name,
            () => new V1ServiceAccount(),
            sa => sa.Metadata.Labels = PodLabels(router),
            cancellationToken).ConfigureAwait(false);

        var role = await client.EnsureOwnedAsync<V1Role>(router, name,
            () => new V1Role(),
            r =>
            {
                r.Metadata.Labels = PodLabels(router);
                r.Rules =
                [
                    new V1PolicyRule
                    {
                        ApiGroups = ["kobblestone.io"], Resources = ["routes"], Verbs = ["get", "list", "watch"],
                    },
                ];
            },
            cancellationToken).ConfigureAwait(false);

        var binding = await client.EnsureOwnedAsync<V1RoleBinding>(router, name,
            () => new V1RoleBinding(),
            b =>
            {
                b.Metadata.Labels = PodLabels(router);
                b.RoleRef = new V1RoleRef { ApiGroup = V1Role.KubeGroup, Kind = V1Role.KubeKind, Name = name };
                b.Subjects =
                [
                    new Rbacv1Subject
                    {
                        Kind = V1ServiceAccount.KubeKind, Name = name, NamespaceProperty = router.Namespace(),
                    },
                ];
            },
            cancellationToken).ConfigureAwait(false);

        var webhookBaseUrl = ObsidianConfig.WebhookBaseUrl(configuration);
        var config = await client.EnsureOwnedAsync<V1ConfigMap>(router, name,
            () => new V1ConfigMap(),
            cm =>
            {
                cm.Metadata.Labels = PodLabels(router);
                cm.Data = new Dictionary<string, string>
                {
                    [ObsidianConfig.ProvidersFile] = ObsidianConfig.RouterProviders(router),
                    [ObsidianConfig.DocumentFile] = ObsidianConfig.RouterDocument(router, webhookBaseUrl),
                };
            },
            cancellationToken).ConfigureAwait(false);

        return account is null || role is null || binding is null || config is null
            ? $"A ServiceAccount, Role, RoleBinding or ConfigMap named {name} exists, but does not belong to the " +
              "Router. Delete or rename it."
            : null;
    }

    /// <summary>Name of the router Pods' ServiceAccount, Role, RoleBinding and ConfigMap.</summary>
    private static string ObsidianName(V1Alpha1Router router) => $"{router.Name()}-router";

    private async Task<V1Deployment> EnsureDeploymentAsync(V1Alpha1Router router, CancellationToken cancellationToken)
    {
        var deploy = await client.GetAsync<V1Deployment>(router.Name(), router.Namespace(), cancellationToken)
            .ConfigureAwait(false);

        if (deploy is null)
        {
            deploy = new V1Deployment { Metadata = new V1ObjectMeta(), Spec = new V1DeploymentSpec() };

            ApplyDeployment(deploy, router);

            deploy = await client.CreateAsync(deploy, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ApplyDeployment(deploy, router);

            deploy = await client.UpdateAsync(deploy, cancellationToken).ConfigureAwait(false);
        }

        return deploy;
    }

    private static void ApplyTcpRoute(V1TCPRoute route, V1Alpha1Router router)
    {
        route.Metadata.Name = router.Name();
        route.Metadata.NamespaceProperty = router.Namespace();

        route.Spec.ParentRefs = router.Spec.TcpRoute?.ParentRefs;
        route.Spec.Rules =
        [
            new V1TCPRouteSpecRules
            {
                BackendRefs =
                [
                    new V1TCPRouteSpecRulesBackendRefs
                    {
                        Name = router.Name(),
                        Port = router.Spec.Service?.Port ?? MinecraftConstants.DefaultMinecraftPort
                    }
                ]
            }
        ];

        route.WithOwnerReference(router);
    }

    private static void ApplyDeployment(V1Deployment deploy, V1Alpha1Router router)
    {
        deploy.Metadata.Name = router.Name();
        deploy.Metadata.NamespaceProperty = router.Namespace();
        deploy.Metadata.Labels = PodLabels(router);

        deploy.Spec.Replicas = router.Spec.Replicas;
        deploy.Spec.Selector = new V1LabelSelector { MatchLabels = PodLabels(router) };
        deploy.Spec.Template = new V1PodTemplateSpec
        {
            Metadata = new V1ObjectMeta { Labels = PodLabels(router) },
            Spec = new V1PodSpec
            {
                NodeName = router.Spec.Pod?.NodeName,
                Affinity = router.Spec.Pod?.Affinity,
                NodeSelector = router.Spec.Pod?.NodeSelector,
                Tolerations = router.Spec.Pod?.Tolerations,
                ServiceAccountName = ObsidianName(router),
                Volumes =
                [
                    new V1Volume
                    {
                        Name = "config",
                        ConfigMap = new V1ConfigMapVolumeSource { Name = ObsidianName(router) },
                    },
                ],
                Containers =
                [
                    new V1Container
                    {
                        Name = "router",
                        Image = router.Spec.Pod?.Image ?? ContainerImages.Obsidian,
                        ImagePullPolicy = router.Spec.Pod?.ImagePullPolicy,
                        // Obsidian reads the Router's Routes itself (kobblestone provider) and its static routes from the
                        // ConfigMap. Without the api provider, its REST API is read-only.
                        Args = new List<string>
                            {
                                "--api-binding", $":{ObsidianConfig.ApiPort}",
                                "--providers-config", $"{ObsidianConfig.MountPath}/{ObsidianConfig.ProvidersFile}",
                            }
                            .Concat(router.Spec.Networking?.ProxyProtocol?.Receive is true
                                ? ["--receive-proxy-protocol"]
                                : [])
                            .Concat(router.Spec.Networking?.ProxyProtocol?.Send is true
                                ? ["--use-proxy-protocol"]
                                : [])
                            .Concat(router.Spec.Networking?.ProxyProtocol?.TrustedProxies is { } trustedProxies
                                ? ["--trusted-proxies", string.Join(",", trustedProxies)]
                                : [])
                            .Concat(router.Spec.Networking?.AllowAddresses is { } allowAddresses
                                ? ["--clients-to-allow", string.Join(",", allowAddresses)]
                                : [])
                            .Concat(router.Spec.Networking?.DenyAddresses is { } denyAddresses
                                ? ["--clients-to-deny", string.Join(",", denyAddresses)]
                                : [])
                            .Concat(router.Spec.Networking?.MaxConnectionsPerSecond is { } maxConnectionsPerSecond
                                ? ["--connection-rate-limit", maxConnectionsPerSecond.ToString()]
                                : [])
                            .Concat(router.Spec.Networking?.BackendDialTimeout is { } backendDialTimeout
                                ? ["--backend-dial-timeout", backendDialTimeout]
                                : [])
                            .ToList(),
                        Ports =
                        [
                            new V1ContainerPort
                            {
                                Name = "minecraft", ContainerPort = MinecraftConstants.DefaultMinecraftPort,
                            },
                            new V1ContainerPort { Name = "api", ContainerPort = ObsidianConfig.ApiPort }
                        ],
                        // Ready once HAProxy runs and every provider has read its source: a new Pod gets no players
                        // before it knows the routes.
                        ReadinessProbe = new V1Probe
                        {
                            HttpGet = new V1HTTPGetAction { Path = "/healthz", Port = "api" },
                            PeriodSeconds = 2,
                            FailureThreshold = 3
                        },
                        Resources = router.Spec.Resources,
                        VolumeMounts =
                        [
                            new V1VolumeMount
                            {
                                Name = "config", MountPath = ObsidianConfig.MountPath, ReadOnlyProperty = true,
                            },
                        ]
                    }
                ]
            }
        };

        deploy.WithOwnerReference(router);
    }

    private static void ApplyService(V1Service service, V1Alpha1Router router)
    {
        service.Metadata.Name = router.Name();
        service.Metadata.NamespaceProperty = router.Namespace();
        service.Metadata.Annotations = router.Spec.Service?.Annotations;
        service.Metadata.Labels = PodLabels(router);

        service.Spec.Type = router.Spec.Service?.Type ?? "ClusterIP";
        service.Spec.Selector = PodLabels(router);
        service.Spec.ExternalTrafficPolicy = router.Spec.Service?.ExternalTrafficPolicy;
        service.Spec.IpFamilyPolicy = router.Spec.Service?.IpFamilyPolicy;
        service.Spec.Ports =
        [
            new V1ServicePort
            {
                Name = "minecraft",
                Port = router.Spec.Service?.Port ?? MinecraftConstants.DefaultMinecraftPort,
                TargetPort = MinecraftConstants.DefaultMinecraftPort
            }
        ];

        service.WithOwnerReference(router);
    }

    private static Dictionary<string, string> PodLabels(V1Alpha1Router router) =>
        new() { { "kobblestone.io/router", router.Name() } };
}
