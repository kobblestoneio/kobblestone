- [v0.5.0-alpha4](#v050-alpha4)
- [v0.5.0-alpha3](#v050-alpha3)
- [v0.5.0-alpha2](#v050-alpha2)
- [v0.5.0-alpha1](#v050-alpha1)

# v0.5.0-alpha4

Image: `ghcr.io/kobblestoneio/kobblestone:0.5.0-alpha4`; manifests at `get.kobblestone.io/v0.5.0-alpha4/kobblestone.yaml`. It is not tagged `latest`.

## Changes by Kind

### Feature

- While a hibernating server starts after a player woke it, the server list keeps showing it as sleeping (`Sleeping, join to wake it up`) instead of the message that asks players to join again. A player who joins after the 25 seconds the router holds them still gets that message.

### Dependency

- Update Obsidian from 0.3.0-alpha1 to [0.3.0](https://github.com/kobblestoneio/obsidian/blob/main/CHANGELOG.md#v030) for `Router`s and `Server` sidecars. Router Pods and servers are restarted once. A `Router` with `spec.pod.image` keeps its image.

# v0.5.0-alpha3

Image: `ghcr.io/kobblestoneio/kobblestone:0.5.0-alpha3`; manifests at `get.kobblestone.io/v0.5.0-alpha3/kobblestone.yaml`. It is not tagged `latest`.

## Changes by Kind

### Bug or Regression

- Fix the operator failing to reconcile `Pod`s (`pods ... is forbidden: ... cannot get resource "pods"` in its log) since v0.5.0-alpha1: the permission to get `Pod`s came with the removed route registration. `FileBrowser`s did not follow their server to another node, and `Bot`s did not notice their `Pod`s changing. Upgrade with the manifest or chart of this release, which adds the permission.

# v0.5.0-alpha2

Image: `ghcr.io/kobblestoneio/kobblestone:0.5.0-alpha2`; manifests at `get.kobblestone.io/v0.5.0-alpha2/kobblestone.yaml`. It is not tagged `latest`.

## Changes by Kind

### Bug or Regression

- Fix `Server`s never becoming ready on clusters whose DNS does not answer `localhost` (e.g. k3s): the Obsidian sidecar forwarded players to `localhost:25566`, which Obsidian resolves through DNS rather than `/etc/hosts`, so it rejected every connection, the server image's startup probe included, and the server was restarted over and over. The sidecar forwards to `127.0.0.1:25566` now.

# v0.5.0-alpha1

A pre-release to try Obsidian as the router of `Router`s and the proxy sidecar of `Server`s. Image: `ghcr.io/kobblestoneio/kobblestone:0.5.0-alpha1` (amd64 and arm64); manifests at `get.kobblestone.io/v0.5.0-alpha1/kobblestone.yaml`. It is not tagged `latest`, and the Helm chart does not support it yet.

## Summary

Kobblestone 0.5 routes players with [Obsidian](https://github.com/kobblestoneio/obsidian) instead of mc-router, and makes `autoSleep.mode: Hibernate` work end to end:

- **Obsidian in `Router`s**: router Pods read their `Route`s themselves, so routes no longer have to be registered on each Pod, and a new Pod only gets players once it knows all routes.
- **Obsidian as the `Server` sidecar**: players still connect through a sidecar next to the server; it reports when the server has been empty, without the operator being asked.
- **Hibernation that wakes up**: a hibernating server is started when a player joins through a `Router`. The router holds the player while the server starts, and shows the server as sleeping in the server list.
- **New permissions**: the operator creates a `ServiceAccount`, `Role` and `RoleBinding` per `Router`.

## Upgrade Notes

- Upgrade with the complete manifest of this release. It changes the `Route` CRD (`status.wake`, a new selectable field) and the operator's permissions: it manages `ServiceAccount`s, `Role`s, `RoleBinding`s and `ConfigMap`s, and no longer updates `Pod`s.
- `Router` Pods are replaced by Pods running Obsidian (`ghcr.io/kobblestoneio/obsidian:0.3.0-alpha1`). A `Router` with `spec.pod.image` keeps that image, which must now be an Obsidian image: remove the field to use the default.
- Every `Server` is restarted once: its sidecar is replaced by Obsidian, configured through a new `ConfigMap` `<server>-proxy`.
- Each `Router` gets a `ServiceAccount`, `Role`, `RoleBinding` and `ConfigMap` named `<router>-router`. Existing objects with these names that the `Router` (or for `<server>-proxy`, the `Server`) does not own are not changed; the `Router` reports `ResourceConflict`, the `Server` `ConfigMapConflict`, until they are deleted or renamed.
- Router Pods and server sidecars send webhooks to the operator's `Service`. The manifests set its address (`Operator__WebhookBaseUrl`); without it, the operator assumes the Helm chart's default `Service` `kobblestone` in its namespace.
- `Route`s report the condition `Accepted` instead of `Registered`. A `Route` whose `Router` is missing, whose hostname the `Router` does not accept, or whose backend is missing is no longer routed (its `status.hostname` and `status.backend` are cleared); before, the router kept routing what it had registered.
- The operator's endpoint `/webhooks/proxy/auto-scale/...` is removed; Obsidian's webhooks use `/webhooks/obsidian/...`.

## Changes by Kind

### Feature

- `Router`s run [Obsidian](https://github.com/kobblestoneio/obsidian), Kobblestone's own router, in place of mc-router. The router reads the `Router`'s `Route`s from the API server (with the `ServiceAccount` `<router>-router`) and its `staticRoutes` from the `ConfigMap` `<router>-router`, and applies changes without restarting. A `Route` and a static route with the same hostname: the `Route` wins, as before. The router's REST API on port 8080 is read-only (`GET /api/v1/routes` shows each route's source and players), and Pods are ready once they have read all routes (`/healthz`).
- `autoSleep.mode: Hibernate` works end to end. The server's Obsidian sidecar reports a server without players for `autoSleep.timeoutSeconds` to the operator, which hibernates it; the time starts once the server answers, so a slowly starting server is not hibernated before its first player can join. A player joining through a `Router` wakes the server: the router holds the player for up to 25 seconds and lets them in once the server is up, or asks them to join again. While the server hibernates, the server list shows it as sleeping, with its last known version. `Route`s to such servers show `status.wake`.
- Changing `autoSleep` no longer restarts the server: the sidecar reads its configuration from the mounted `ConfigMap` `<server>-proxy`.
- New condition `Accepted` on `Route`s, with the reasons `Accepted`, `RouterNotFound`, `HostnameNotAccepted` and `BackendNotFound`.

### Bug or Regression

- Fix `autoSleep.mode: Hibernate` never hibernating a server: the sidecar was given no webhook URL, so the operator was never told the server was empty. Fix hibernating servers never being woken up: nothing requested the wake-up.
- Fix a wake-up requested right after a server went to sleep being lost: the reconcile acting on the hibernation removed the new `kobblestone.io/wake-up` annotation together with `kobblestone.io/hibernate`.

### Other (Cleanup or Flake)

- The operator no longer registers routes on router Pods (the `RoutesSynced` readiness gate and Pod condition are gone) and no longer attaches the finalizer `kobblestone.io/deleteRoute` to `Route`s; it still removes it from existing ones.
- Releases are built by GitHub Actions: CI builds the operator, checks that the committed manifests are up to date and builds all images for amd64 and arm64; tags `v*` publish the operator image and the GitHub release.

### Dependency

- Replace `itzg/mc-router` 1.56.5 with `ghcr.io/kobblestoneio/obsidian` 0.3.0-alpha1 for `Router`s and `Server` sidecars.
