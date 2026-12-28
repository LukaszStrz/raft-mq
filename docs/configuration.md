# Configuration

A hosted node is configured in two places: `RaftMqOptions`, set in `AddRaftMq`, and the builder
that `AddRaftMq` returns, which picks the transport, storage and state machine.

```csharp
builder.Services
    .AddRaftMq(options =>
    {
        options.ClusterName = "orders";
        options.Bootstrap = BootstrapMode.ExpectInitialMembers(3);
        options.Metadata["zone"] = "eu-west-1a";
    })
    .UseRabbitMq(rabbit => rabbit.ConnectionString = "amqps://orders:secret@broker.internal:5671/orders")
    .UseFileStorage("/var/lib/orders/raft")
    .UseStateMachine<OrdersStateMachine>();
```

`AddRaftMq` registers one node per service collection; a second call throws. It registers
`IRaftNode` (always the node the host runs now), `IStateMachineAccessor<T>` for the state machine
type, and the hosted service that starts and stops the node.

`RaftMqOptions` is an ordinary options class, so you can also bind it from configuration, for
example `builder.Services.Configure<RaftMqOptions>(builder.Configuration.GetSection("RaftMq"))`
after `AddRaftMq`. `NodeId` and `Bootstrap` are not plain values, so set them in code.

## Validation

The options are checked when the host starts. Invalid options stop the start with an
`OptionsValidationException` that lists every problem at once. The rules:

- `ClusterName` is set, `Bootstrap` is set, and `NodeId`, if set, is not the all-zero id.
- Every time span is positive.
- `HeartbeatInterval` < `ElectionTimeoutMin` ≤ `ElectionTimeoutMax`.
- `StaleNodeTimeout` ≥ 2 × the larger of `ElectionTimeoutMax` and `DiscoveryHeartbeatInterval`.
- `ProposalRetryWindow` < `ClientSessionTimeout`.
- `MinVoters` ≥ 1; `SnapshotChunkBytes`, `SnapshotThresholdEntries` and `SnapshotThresholdBytes`
  are positive; `MaxBatchBytes` leaves room for at least one entry header.
- `Metadata` holds at most 64 key/values and 8,192 characters, with no empty keys or `null` values.

When the node starts, a full batch of `MaxBatchBytes` and a base64-encoded snapshot chunk of
`SnapshotChunkBytes`, each with about 4 KiB for the message envelope, must fit the transport's
largest message (`RabbitMqTransportOptions.MaxMessageSize`). If not, the start fails and the
message names the setting to lower.

Every node of a cluster should use the same timing settings. Use the same `MaxMessageSize`,
`MaxBatchBytes` and `SnapshotChunkBytes` on every node too, or at least make sure each node's
`MaxMessageSize` is as large as the largest message any other node sends. A node drops incoming
messages larger than its own `MaxMessageSize`, so a peer that sends bigger batches or snapshot
chunks can never replicate to it. The node logs a warning (event 13) when that happens.

## Cluster and identity

| Option | Default | Description |
| --- | --- | --- |
| `ClusterName` | (required) | Nodes with the same name on the same broker form one cluster. With RabbitMQ the name becomes part of queue and exchange names, which may be at most 255 UTF-8 bytes. |
| `NodeId` | `null` (new id on every start) | The node's id. Leave it `null` with in-memory storage. With `UseFileStorage` it is optional: the host stores the id in the storage directory and reuses it on every start, so `NodeId` only names the node on its very first start. With your own durable storage (`UseStorage`), set it to the same value on every start, for example with `NodeId.FromEnvironmentOrNew()`, which reads `RAFTMQ_NODE_ID` or makes a new id. |
| `Bootstrap` | `ExpectInitialMembers(3)` | How a node with no stored configuration forms the cluster: `BootstrapMode.ExpectInitialMembers(n)` or `BootstrapMode.Single`. See [Bootstrap](membership.md#bootstrap). |
| `Metadata` | empty | Key/values the node announces to the others, such as host or zone. Other nodes see them in `IRaftNode.DiscoveredNodes`. |

## Behavior

| Option | Default | Description |
| --- | --- | --- |
| `AutoMembership` | `true` | The leader adds every node it hears as a learner, promotes it once it caught up, and demotes and removes stale members. With `false`, call `AddMemberAsync` and `RemoveMemberAsync` yourself. See [Membership](membership.md). |
| `ProposalForwarding` | `true` | A node that is not the leader forwards proposals to the leader. With `false`, `ProposeAsync` on such a node throws `NotLeaderException` naming the leader. |
| `LeaveOnShutdown` | `null` (by storage) | Whether the node leaves the cluster gracefully when the host stops. With `false` it stops as if it crashed and stays a member, so it can resume with the same id and storage. The default leaves with in-memory storage and stays with durable storage such as `UseFileStorage`. The only voter of a cluster never leaves. See [Leaving versus restarting](membership.md#leaving-versus-restarting). |
| `MinVoters` | 3 | The fewest voters the leader keeps when it demotes or removes stale members. Capped at the size the cluster bootstrapped with. See [The minimum voter floor](membership.md#the-minimum-voter-floor). |

## Timing

The defaults suit a broker hop of about 1 to 10 ms.

| Option | Default | Description |
| --- | --- | --- |
| `HeartbeatInterval` | 150 ms | How often the leader sends heartbeats to its followers. |
| `ElectionTimeoutMin` | 1 s | Shortest election timeout. A follower that hears no leader for a random time between the minimum and maximum starts an election. |
| `ElectionTimeoutMax` | 2 s | Longest election timeout. |
| `DiscoveryHeartbeatInterval` | 1 s | How often the node announces itself on the control channel. |
| `BootstrapTimeout` | 30 s | How long a node that locked a bootstrap set waits for it to form before it gives up its identity. Also how long, at most, a starting node waits for the leader of an existing cluster whose members it hears before it bootstraps on its own. |
| `StaleNodeTimeout` | 30 s | How long a member may stay silent before the leader demotes it (a voter) or removes it (a learner). |
| `LeaveTimeout` | 10 s | How long `LeaveAsync` waits for the cluster to remove the node before it throws `TimeoutException`. |
| `ClientSessionTimeout` | 1 h | How long, in cluster time, a node's client session may stay idle before every node forgets it. |
| `ProposalRetryWindow` | 1 min | How long after an unknown outcome a retry with the same `ProposalId` is safe. |

Failover takes roughly one election timeout after the leader dies: lower the election timeouts for
faster failover, at the cost of more needless elections when the broker is slow.

## Replication and snapshots

| Option | Default | Description |
| --- | --- | --- |
| `MaxBatchBytes` | 256 KiB | Most log entry bytes in one replication message, and so the largest command `ProposeAsync` accepts. |
| `SnapshotChunkBytes` | 256 KiB | Size of the chunks a snapshot is sent in to a node that is too far behind. |
| `SnapshotThresholdEntries` | 10,000 | Take a snapshot and compact the log after this many applied entries. |
| `SnapshotThresholdBytes` | 64 MiB | Take a snapshot and compact the log after this many applied payload bytes. |

A leader puts a snapshot that is due off while it sends its last one to another node, within limits
(see [The state machine](concepts.md#the-state-machine)).

Large messages delay the heartbeats queued behind them in a node's inbox, so raise the batch and
chunk sizes with care.

## Transport

### RabbitMQ

`UseRabbitMq` comes from the `RaftMq.Transport.RabbitMQ` package and sets `RabbitMqTransportOptions`:

| Option | Default | Description |
| --- | --- | --- |
| `ConnectionString` | `amqp://guest:guest@localhost:5672` | The broker's AMQP URI, such as `amqp://user:password@host:5672/vhost`. Use `amqps://` for TLS. |
| `MessageTtl` | 4 s | How long a message may wait in a node's inbox before the broker drops it. Keep it about twice `ElectionTimeoutMax`. |
| `MaxMessageSize` | 16 MiB | Largest message the transport sends or receives. Larger messages are dropped, outgoing and incoming. Keep it at or below the broker's `max_message_size`, and the same on every node. |
| `PrefetchCount` | 256 | How many delivered messages the node may hold before it has handled them. While the node falls behind, the rest wait in the broker, where `MessageTtl` discards stale ones, instead of filling the node's memory. 1 to 65535. |
| `ReconnectInitialDelay` | 250 ms | Wait before the first reconnect attempt after the connection is lost. Doubles with each failure. |
| `ReconnectMaxDelay` | 5 s | Longest wait between reconnect attempts. The transport keeps trying until it is disposed. |

Invalid settings fail the host's start with an `ArgumentException` naming the setting. The broker
must be reachable when the node starts: the first connection is not retried, so the host's start
fails. Connections lost later are retried with backoff and jitter, and while the transport is
disconnected, outgoing messages are dropped (Raft resends what matters). An incoming message
larger than `MaxMessageSize` is dropped before it is read, without closing the connection, and
counted in the transport's metric. The transport logs through the host's `ILoggerFactory`.

### In memory

`UseInMemoryTransport()` connects nodes in the same process, for tests and demos. Pass an
`InMemoryTransportHub` to keep test clusters apart; without one, all nodes share
`InMemoryTransportHub.Shared`.

### Other transports

`UseTransport(provider => ...)` takes a factory for any `ITransport`. The host calls it for every
node it starts, and the node disposes the transport when it stops.
[Writing a transport plugin](plugin-authoring.md) explains how to build one.

## Storage

| Method | Description |
| --- | --- |
| `UseInMemoryStorage()` | The default. The node forgets everything when the process stops, so leave `NodeId` unset. |
| `UseFileStorage(directory, configure)` | Keeps term, vote, log and snapshots in `directory`, which belongs to this node alone and is created if missing, on Linux and macOS readable by its owner only (see [Storage](concepts.md#storage)). The host also keeps the node's id there, in a `node-id` file, so the node resumes under the same id on every start. To start over as a new node, delete the whole directory, never only that file. |
| `UseStorage(provider => ...)` | A factory for any `IRaftStorage`. |

`UseFileStorage` takes an optional `Action<FileStorageOptions>`:

| Option | Default | Description |
| --- | --- | --- |
| `FlushMode` | `Always` | `Always` forces every write to the disk. `MetadataOnly` forces term, vote, configuration and snapshots but leaves log writes to the operating system's cache: faster, but a power loss can lose committed data. |
| `SegmentSize` | 64 MiB | Size at which the log moves on to a new segment file. At least 4 KiB. |

See [Storage](concepts.md#storage) for which storage to choose.

## State machine

| Method | Description |
| --- | --- |
| `UseStateMachine<T>()` | Creates a new `T` for every node the host starts, with constructor arguments from the service provider. |
| `UseStateMachine<T>(provider => ...)` | Same, with your own factory. It must return a new instance with empty state. |

The host disposes the state machine (if it is disposable) once its node has stopped. Read the
current instance through `IStateMachineAccessor<T>.Current`, never a kept reference: the host
replaces it when it replaces the node (see [Removed nodes](membership.md#removed-nodes)).
