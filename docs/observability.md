# Observability

> **Coming soon.** Logging categories, metrics, tracing and the health check are being built in
> [T30](https://github.com/LukaszStrz/raft-mq/issues/42). This page will document them once that
> work is merged. Until then, see [Observability](../spec/SPEC.md#observability) in the
> specification for the plan.

What you can use today:

- **Logs.** A hosted node logs through the host's `ILoggerFactory`. With `RaftNodeBuilder`, pass one
  with `UseLoggerFactory`.
- **Status.** `IRaftNode.GetStatus()` returns a `RaftNodeStatus` with the node's role, term,
  leader, configuration, log, commit and applied indexes, `IsDegraded` and
  `SplitBootstrapIncarnations`, for your own health checks and dashboards.
- **Events.** `LeaderChanged`, `RoleChanged` and `MembershipChanged` on `IRaftNode`.
- **Discovery.** `IRaftNode.DiscoveredNodes` lists the nodes heard on the control channel, with
  their metadata and when they were last seen.
