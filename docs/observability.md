# Observability

raft-mq reports what it does through the standard .NET channels: `ILogger` for logs,
`System.Diagnostics.Metrics` for metrics, `ActivitySource` for traces, and a health check for
`Microsoft.Extensions.Diagnostics.HealthChecks`. Nothing needs to be turned on in raft-mq itself:
wire them up in your application as you would for any library.

## OpenTelemetry in one step

With the [OpenTelemetry .NET SDK](https://opentelemetry.io/docs/languages/dotnet/), subscribe to
raft-mq's meter and activity source by name:

```csharp
using RaftMq;
using RaftMq.Transport.RabbitMQ;

builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddMeter(RaftMqDiagnostics.MeterName)         // "RaftMq"
        .AddMeter(RabbitMqTransport.MeterName)         // "RaftMq.Transport.RabbitMQ"
        .AddOtlpExporter())
    .WithTracing(tracing => tracing
        .AddSource(RaftMqDiagnostics.ActivitySourceName) // "RaftMq"
        .AddOtlpExporter());
```

`AddOpenTelemetry` comes from the `OpenTelemetry.Extensions.Hosting` package and
`AddOtlpExporter` from `OpenTelemetry.Exporter.OpenTelemetryProtocol`. Any other exporter works the
same way.

### See it in the Aspire dashboard

The sample runs as an [Aspire](https://aspire.dev) stack (`aspire run`, see
[the samples README](../samples/README.md#run-it-with-aspire)), which is a quick way to see what
raft-mq reports. Its service defaults
([`samples/RaftMq.Samples.ServiceDefaults`](../samples/RaftMq.Samples.ServiceDefaults/ServiceDefaultsExtensions.cs))
subscribe to the meters and activity source above and export over OTLP only when
`OTEL_EXPORTER_OTLP_ENDPOINT` is set, as Aspire sets it. Each node shows up as a service of its own:

- **Metrics**, meter `RaftMq`: every node's `raftmq.node.term`, `raftmq.node.role`, log indexes and
  `raftmq.elections`. Kill the leader from the raft-mq dashboard and the survivors' election count
  and term go up.
- **Traces**: a write from the raft-mq dashboard is one trace, from the dashboard's HTTP call to the
  node's `PUT /kv/{key}` and its `raftmq.propose` span.
- **Structured logs**: the nodes' logs, with the [event ids](#events-to-watch) below.

![raft-mq metrics of three nodes in the Aspire dashboard](images/aspire-metrics.png)

## Logging

A hosted node logs through the host's `ILoggerFactory`. With `RaftNodeBuilder`, pass one to
`UseLoggerFactory`; without one, nothing is logged.

### Categories

| Category | What it logs |
| --- | --- |
| `RaftMq.Engine.RaftNode` | The node's loop: role and term changes, configuration changes, bootstrap, leaving, removal, split bootstrap, and every message sent and received (at Trace). |
| `RaftMq.Engine.Applier` | Applying entries and snapshots. |
| `RaftMq.Engine.EventDispatcher` | Exceptions thrown by your `LeaderChanged`, `RoleChanged` and `MembershipChanged` handlers. |
| `RaftMq.Discovery` | Nodes heard on the control channel. |
| `RaftMq.Serialization.InboundEnvelopeFilter` | Messages dropped because they come from another protocol version or cluster, or are malformed. |
| `RaftMq.Hosting` | The hosted service: starting nodes, leaving on shutdown, replacing a node that gave up its id. |
| `RaftMq.Transport.RabbitMQ.RabbitMqTransport` | The RabbitMQ connection: start, loss, reconnects, broker flow control, dropped messages. |

Filter them as usual, for example in `appsettings.json`:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "RaftMq": "Information",
      "RaftMq.Discovery": "Warning"
    }
  }
}
```

### Levels

- **Information:** elections and role changes, configuration changes, bootstrap, snapshots,
  leaving, and the host starting or replacing nodes. A healthy cluster logs a few lines when it
  forms and on each leader change, and is quiet otherwise.
- **Warning:** something needs attention but the node carries on: a lost broker connection, a
  dropped message from another version or cluster, a failed snapshot, a bootstrap that timed out,
  a removal.
- **Error and Critical:** the node or a part of it stopped, or an operator must act. See below.
- **Debug and Trace:** details for troubleshooting. Trace logs every message sent and received, so
  keep it off in production.

Dropped messages from another protocol version or cluster, and malformed ones, are logged as a
warning once per sender and reason, at most 10 times a minute in all; repeats go to Debug. One
misconfigured node cannot flood your logs.

### Events to watch

Event ids are unique within each assembly. These are the ones worth an alert or a search:

| Id | Level | Category | Meaning |
| --- | --- | --- | --- |
| 1001 | Warning | `InboundEnvelopeFilter` | A node runs another protocol version. All nodes must run the same major and minor version. |
| 1002 | Warning | `InboundEnvelopeFilter` | A message from another cluster reached this node: check the cluster names and the broker setup. |
| 1003, 1004 | Warning | `InboundEnvelopeFilter` | A malformed message. Something other than raft-mq publishes to the cluster's exchanges. |
| 2001 | Information | `RaftNode` | The node's role, term or leader changed. |
| 2002 | Critical | `RaftNode` | The node stopped because its loop failed, for example on a storage error. |
| 2010 | Information | `RaftNode` | The node uses a new configuration (voters, learners, tombstones). |
| 2011 | Warning | `RaftNode` | The node was removed from the cluster; it wipes its storage and stops. |
| 2015 | Warning | `RaftNode` | Bootstrap timed out after locking a set; the node gives up its id. |
| 2016 | Warning | `RaftNode` | Split bootstrap detected; the leader appends `Dissolve`. |
| 2017 | Error | `RaftNode` | `SplitBootstrap`: the clusters could not merge by themselves. An operator must merge them. |
| 2018, 2019 | Warning | `RaftNode` | The cluster dissolved, or a member gave up its id, to join the other cluster after a split bootstrap. |
| 2023 | Error | `RaftNode` | `SplitBootstrap`: a member cut off from its own leader may hold data, so it keeps its id, but it can't learn whether its cluster dissolved. If its cluster is gone, wipe the node. |
| 2021 | Warning | `RaftNode` | Leaving timed out (`LeaveTimeout`); the node stays a member. |
| 2104 | Warning | `Applier` | Taking a snapshot failed; it is tried again at the next threshold. |
| 2106 | Critical | `Applier` | The applier stopped, for example because a snapshot could not be restored. The node stops. |
| 2201 | Error | `EventDispatcher` | One of your event handlers threw. |
| 5003 | Warning | `Hosting` | The node could not leave the cluster on shutdown and stops as a member. |
| 5004 | Information | `Hosting` | A node gave up its id; the host starts a new node. |
| 5005 | Error | `Hosting` | Starting a node failed; the host retries with a new id after a delay. |
| 5006 | Critical | `Hosting` | The node stopped after a failure and is not restarted; restart the application. |
| 5008 | Critical | `Hosting` | The host's node supervisor failed; nodes are no longer replaced. |
| 2, 8 | Warning | `RabbitMqTransport` | The connection was lost, and a reconnect attempt failed. |
| 9 | Information | `RabbitMqTransport` | Reconnected. |
| 10 | Warning | `RabbitMqTransport` | The broker blocks publishing (for example on a memory alarm); messages are dropped until it unblocks. |
| 13 | Warning | `RabbitMqTransport` | An incoming message larger than `MaxMessageSize` was dropped: a peer sends larger messages than this node accepts. At most one warning a minute; the rest are logged at Debug. |

## Metrics

Every node reports to the meter `RaftMq` (`RaftMqDiagnostics.MeterName`). A node started by
`AddRaftMq` uses the application's `IMeterFactory`; with `RaftNodeBuilder`, pass one to
`UseMeterFactory`, or the node reports to a meter shared by the whole process.

Every measurement is tagged `raftmq.cluster` (the cluster name) and `raftmq.node` (the node id),
so one dashboard can show every node of every cluster.

### Gauges

| Instrument | Unit | Meaning |
| --- | --- | --- |
| `raftmq.node.term` | `{term}` | The node's current term. A term that keeps rising means repeated elections. |
| `raftmq.node.role` | `{role}` | 1 for the node's role and 0 for the others, tagged `raftmq.role`: `follower`, `pre_candidate`, `candidate`, `leader`, `learner`. Sum the `leader` series per cluster: anything but 1 for long means trouble. |
| `raftmq.log.commit_index` | `{entry}` | The highest index the node knows is committed. |
| `raftmq.log.applied_index` | `{entry}` | The highest index the node has applied. Falling behind `commit_index` means a slow state machine. |
| `raftmq.log.last_index` | `{entry}` | The index of the last entry in the node's log. |
| `raftmq.log.entries` | `{entry}` | Entries kept in the log after the latest snapshot. Drops when a snapshot is taken, which a leader puts off for a while when it is sending its last one to another node. |

### Counters

| Instrument | Unit | Meaning |
| --- | --- | --- |
| `raftmq.messages.sent` | `{message}` | Messages handed to the transport, tagged `raftmq.message.type`. |
| `raftmq.messages.received` | `{message}` | Messages of this cluster received from other nodes, tagged `raftmq.message.type`. |
| `raftmq.messages.dropped` | `{message}` | Messages dropped, tagged `raftmq.drop.reason` and, where known, `raftmq.message.type`. |
| `raftmq.elections` | `{election}` | Elections the node started as a candidate. |

Message types are tagged in snake case, such as `append_entries`, `request_vote` or `heartbeat`;
[Protocol](protocol.md#message-reference) describes each one. Drop reasons:

| `raftmq.drop.reason` | Meaning |
| --- | --- |
| `malformed` | The payload could not be read. |
| `version_mismatch` | The sender runs another protocol version. |
| `foreign_cluster` | The sender belongs to another cluster. |
| `discovering` | A Raft message arrived while this node does not belong to a cluster yet. Normal during startup. |
| `other_incarnation` | A Raft message from another instance of a cluster with the same name. See [Split bootstrap](membership.md#split-bootstrap). |
| `queue_full` | The node's input queue was full (4,096 messages): the node cannot keep up. |
| `send_failed` | The transport threw while sending. |

A transport drops messages of its own, which it reports in its own meter. The RabbitMQ plugin's
meter, `RaftMq.Transport.RabbitMQ` (`RabbitMqTransport.MeterName`), has the counter
`raftmq.transport.rabbitmq.dropped_messages`, tagged `reason`: `disconnected`, `blocked`,
`oversized` or `publish_failed` for outgoing messages, and `oversized_inbound` for incoming
messages larger than the node's `MaxMessageSize`.

### Histogram

| Instrument | Unit | Meaning |
| --- | --- | --- |
| `raftmq.proposal.duration` | `s` | Time from a `ProposeAsync` call to its outcome, tagged `raftmq.proposal.outcome`: `applied`, `failed` (the state machine threw), `not_leader` or `unknown`. |

Proposals that fail before they reach the node's loop (a command too large, a call already
cancelled, no leader known with forwarding off) are not recorded.

## Tracing

Proposals are traced through the activity source `RaftMq` (`RaftMqDiagnostics.ActivitySourceName`).
Nothing is recorded unless a listener, such as OpenTelemetry, subscribes to it.

- **`raftmq.propose`** (kind Internal) runs from the `ProposeAsync` call until its outcome, as a
  child of the caller's current activity, so it appears inside your request's trace. Its events:
  - `raftmq.forwarded`, on a follower, with the tag `raftmq.leader`;
  - `raftmq.appended`, with `raftmq.log.index` and `raftmq.term`;
  - `raftmq.committed`.

  It ends when the entry is applied.
- **`raftmq.propose.forwarded`** (kind Server) is how the leader traces a proposal another node
  forwarded to it. V1 does not carry trace context in messages, so this starts a new trace; it has
  the same `raftmq.proposal.id` tag as the follower's activity, and `raftmq.proposal.from` names the
  follower.

Both carry the tags `raftmq.cluster`, `raftmq.node`, `raftmq.proposal.id` (client id and sequence,
such as `d2a1c3e45b6f4a7b8c9d0e1f2a3b4c5d/18`), `raftmq.command.size` and, at the end,
`raftmq.proposal.outcome`. A failed proposal's activity has status Error and the tag `error.type`
with the exception's type.

## Health check

Add the check with `AddRaftMqHealthCheck`, from the `RaftMq.Core` package:

```csharp
builder.Services.AddHealthChecks().AddRaftMqHealthCheck();

var app = builder.Build();
app.MapHealthChecks("/healthz");
```

It checks the node `AddRaftMq` hosts, or else the `IRaftNode` registered in the service provider.
`AddRaftMqHealthCheck` takes an optional name (default `raftmq`), failure status and tags.

| Status | When |
| --- | --- |
| **Unhealthy** | No node is registered; the node has not started; it stopped after a failure; it left the cluster; or its cluster formed beside another cluster of the same name and could not merge (`SplitBootstrap`). |
| **Degraded** | The node knows no leader; it is still discovering; the host is replacing a node that gave up its id; or the leader keeps a stale voter because of `MinVoters` (`RaftNodeStatus.IsDegraded`). |
| **Healthy** | Otherwise. |

A short leaderless spell during an election is normal and shows as Degraded, so **a liveness probe
should fail only on Unhealthy**. ASP.NET Core's health endpoint answers 200 for Degraded by default,
so `/healthz` above is a good liveness probe as it is.

The result's data holds `node`, `role`, `term`, `leader`, `voters`, `learners`, `commitIndex`,
`appliedIndex` and, after a split bootstrap, `splitBootstrapIncarnations`.

## Status, events and discovery

For your own dashboards and checks:

- **Status.** `IRaftNode.GetStatus()` returns a `RaftNodeStatus` with the node's id, role, term,
  leader, configuration, last log index, commit and applied indexes, `IsDegraded` and
  `SplitBootstrapIncarnations`. It is a snapshot, so it is cheap to poll.
- **Log.** `IRaftNode.ReadLogAsync(fromIndex, maxCount)` returns a `RaftLogPage` of the entries
  this node holds, committed or not, with its snapshot, last and commit index. Command entries carry
  the application's command as the state machine receives it, plus the `ProposalId` that made it;
  configuration entries carry their `ClusterConfiguration`. The read runs on the node's event loop,
  so read small pages (a few hundred entries at most). The sample dashboard's Raft log panel uses it.
- **Events.** `LeaderChanged`, `RoleChanged` and `MembershipChanged` on `IRaftNode`. They are raised
  one at a time, in order, on the thread pool; a handler may see a state that has already moved on.
- **Discovery.** `IRaftNode.DiscoveredNodes` lists the nodes heard on the control channel, members
  or not, with their incarnation, term, whether they lead, library version, start time, metadata,
  and when they were first and last heard.
- **Watching without joining.** `DiscoveryObserver.StartAsync(clusterName, transport)` listens to a
  cluster's control channel and keeps the same table without ever sending, so the cluster never sees
  it. Dashboards use it to show every node, including nodes that are not members. An observer
  learns each node's id, term and leadership from its next heartbeat, but its version and metadata
  only from an `Announce`, which nodes send when they, or another node, start.
