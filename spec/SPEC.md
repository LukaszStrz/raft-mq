# Spec: raft-mq — V1

Status: **draft** (updated 2026-12-09). The owner has reviewed every assumption and open question;
the answers are recorded under [Decisions](#decisions) (**D-n**).

## Objective

raft-mq is a .NET library that runs the Raft consensus algorithm with a **message broker as the
only network transport**. Nodes never open connections to each other; every Raft RPC, every
discovery announcement and every heartbeat travels through a broker (RabbitMQ first, Kafka and
others via plugins).

The broker is **only the transport**. raft-mq does not offer a message queue to applications;
what applications get is leader election and a replicated state machine (D-7).

Why this matters: most Raft implementations need every node to know and reach every other node's
address (static peer lists, open ports, service discovery, mTLS between peers). Many .NET shops
already run a broker that every service can reach. raft-mq lets them get leader election and a
replicated, strongly consistent state machine with nothing more than broker credentials.

### Users

- **Application developer** who needs leader election, a distributed lock, or a small replicated
  state (config, job ownership, sequence numbers) across N instances of a service and already has a
  broker.
- **Plugin author** who wants to add support for another broker.
- **Evaluator** who runs the sample app to see the cluster form, elect, fail over and resize.

### User stories (V1)

1. As a developer, I add the `RaftMq.Core` and `RaftMq.Transport.RabbitMQ` packages, give the node a cluster name
   and RabbitMQ connection settings, and N instances of my service form one Raft cluster without
   any peer list.
2. As a developer, I implement `IStateMachine`, submit commands with `ProposeAsync`, and every
   node applies committed commands in the same order.
3. As a developer, I subscribe to leadership changes (`IsLeader`, `LeaderChanged`) to run
   leader-only work.
4. As an operator, I start a new instance and it joins the running cluster automatically; I stop
   one gracefully and it leaves; I kill one and the cluster removes it after a timeout and keeps
   serving as long as a majority remains.
5. As an evaluator, I run `docker compose up` for RabbitMQ, start the sample dashboard, spawn and
   kill nodes from the browser, and watch roles, terms, log indexes and membership change live.

## Concepts and architecture

### Layers

```
┌───────────────────────────────────────────────────────────┐
│ Application: IStateMachine, ProposeAsync, LeaderChanged   │
├───────────────────────────────────────────────────────────┤
│ RaftMq (core)                                             │
│   Raft engine (election, replication, commit, snapshots)  │
│   Membership manager (learners, single-server changes)    │
│   Discovery (announce / heartbeat / stale detection)      │
│   Storage abstraction (log, term/vote, snapshots)         │
│   Serialization + message envelope                        │
├───────────────────────────────────────────────────────────┤
│ ITransport  (the only thing a broker plugin implements)   │
├──────────────┬───────────────┬────────────────────────────┤
│ InMemory     │ RabbitMq      │ Kafka (V1.1, D-2)          │
└──────────────┴───────────────┴────────────────────────────┘
```

The core is broker-agnostic. A plugin only moves opaque byte payloads between logical addresses;
it never interprets Raft messages.

### Why a broker is a valid Raft transport

Raft is designed for an unreliable network: messages may be lost, duplicated, delayed or
reordered, and correctness never depends on delivery. The engine therefore asks very little of the
broker:

- **At-most-once is enough.** No delivery guarantees, no redelivery, no persistence of RPC messages.
  Retries are Raft's own (heartbeats and re-sent AppendEntries).
- **Stale messages are worthless.** RPC messages carry a short TTL (default 2 × election timeout)
  so a node returning from a pause is not flooded with an old backlog.
- **No ordering guarantee is relied on.** Every message carries term and index; the engine
  discards anything stale.
- **Latency is higher than direct TCP** (a broker hop each way). Default timings are scaled for
  that; see [Timing](#timing).

### Transport contract

```csharp
public interface ITransport : IAsyncDisposable
{
    // Start receiving messages addressed to this node and broadcasts for this cluster.
    Task StartAsync(TransportContext context, CancellationToken ct);

    // Point-to-point: Raft RPCs and their responses.
    ValueTask SendAsync(NodeId to, ReadOnlyMemory<byte> payload, CancellationToken ct);

    // Cluster-wide: discovery announcements and heartbeats.
    ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct);

    // Largest payload the broker accepts. The engine's own (smaller) batch and chunk limits
    // must fit under it.
    int MaxMessageSize { get; }

    // NotStarted / Connected / Reconnecting / Faulted, for health checks and metrics.
    TransportState State { get; }
    event EventHandler<TransportState>? StateChanged;
}

public sealed record TransportContext(
    string ClusterName,
    NodeId Self,
    Func<InboundMessage, ValueTask> OnMessage);
```

Contract rules for every plugin (enforced by a shared conformance test suite, see Testing):

- Messages sent to a node are delivered only to that node; broadcasts reach every live node of
  the same cluster, including the sender (the sender filters itself out).
- Clusters with different `ClusterName` on the same broker never see each other's traffic.
- Losing messages, duplicating them, or delivering them late is allowed. Delivering a message to
  the wrong node or the wrong cluster is not.
- `SendAsync` and `BroadcastAsync` never block on the remote side; back-pressure surfaces as a
  dropped message plus a metric, not as an exception into the engine.
- A broker disconnect must be retried by the plugin with backoff; the engine sees it only as
  silence plus `State` changes.
- `OnMessage` may be called concurrently from any thread. The engine only enqueues the message
  into its input `Channel<T>` and returns, so the callback never blocks. A plugin must not rely on
  the callback for back-pressure.
- **One process per NodeId.** Two live processes with the same NodeId must never both receive
  traffic; the second `StartAsync` must fail. (RabbitMQ: the inbox queue is exclusive, so the
  second declare fails.) A duplicate NodeId would mean double voting.

### RabbitMQ mapping (V1 plugin)

| Logical | RabbitMQ object | Properties |
|---|---|---|
| Node inbox | queue `raftmq.{cluster}.node.{nodeId}` | non-durable, exclusive, auto-delete, `x-message-ttl` |
| Point-to-point | direct exchange `raftmq.{cluster}.rpc`, routing key = nodeId | non-durable |
| Broadcast | fanout exchange `raftmq.{cluster}.control`, bound to every inbox | non-durable |

Messages are published without publisher confirms and without `mandatory`. The inbox consumer
acks each message, in batches, once the engine has queued it, with a bounded prefetch
(`PrefetchCount`, default 256), so a node that falls behind leaves its backlog in the broker, where
the TTL discards it, instead of in memory. This is flow control, not redelivery: the inbox is exclusive, so unacked
messages go away with the connection. Incoming messages larger than the node's `MaxMessageSize`
are dropped. Using one inbox for both channels keeps one consumer per node. One
connection and two channels per node (publish / consume) are enough for V1.

### Message envelope

Every payload on the wire is an envelope:

| Field | Purpose |
|---|---|
| `v` | Protocol version as `major.minor` (starts at 1.0). Any mismatch with the receiver's own version → drop and log once (D-10). |
| `cluster` | Cluster name, checked defensively even though topology already isolates clusters. |
| `from`, `to` | NodeIds (`to` empty for broadcast). |
| `type` | Raft RPCs: `RequestVote`, `RequestVoteResult`, `AppendEntries`, `AppendEntriesResult`, `InstallSnapshot`, `InstallSnapshotResult`, `TimeoutNow`, `ReadIndex`, `ReadIndexResult`, `ForwardProposal`, `ForwardProposalResult`. Control channel: `Announce`, `Heartbeat`, `Leave`, `BootstrapLock`, `Removed`. This is the complete V1 list. `RequestVote` and `RequestVoteResult` carry a `preVote` flag; a PreVote never changes the receiver's term or vote. `Dissolve` is a log entry, not a message, so it is not listed. |
| `term` | Sender's current term. |
| `incarnation` | Id of the cluster instance the sender belongs to: a hash of the bootstrap configuration (see [Bootstrap](#bootstrap-forming-the-first-configuration)). Empty while discovering. Raft messages with a different incarnation are dropped. |
| `body` | Type-specific body. |

Serialization is pluggable (`IMessageSerializer`). The default is System.Text.Json with source
generation (D-5): no third-party dependency, and messages stay readable in the RabbitMQ management
UI. A binary serializer (e.g. MessagePack) can be added later behind the same interface if
benchmarks show the wire size matters. Application commands and snapshots are
opaque `byte[]` to the engine; the application serializes them.

Large payloads are split: AppendEntries batches are capped by `MaxBatchBytes` and snapshots are
sent in chunks of `SnapshotChunkBytes` (`InstallSnapshot` with offset/done, as in the Raft paper).
Both default to 256 KiB. RPCs and control traffic share one inbox, so big messages would delay
the heartbeats queued behind them. The transport's `MaxMessageSize` (RabbitMQ 4.x default 16 MiB,
Kafka default 1 MiB) is only an upper bound; startup fails if a configured limit exceeds it.

## Raft engine

Implements the Raft paper (Ongaro & Ousterhout, 2014) and the single-server membership change
from Ongaro's dissertation (§4). V1 features:

- Leader election with randomized timeouts and **PreVote** (dissertation §9.6), so a node that
  was partitioned away does not disrupt the cluster when it returns. PreVote matters more here than
  usual because broker hiccups look like partitions.
- **CheckQuorum**: a leader that has not heard from a majority within an election timeout steps
  down.
- Log replication with batching and pipelining limits, commit on majority, apply in order.
- Snapshots: application-driven via `IStateMachine.CreateSnapshotAsync`, triggered by log size
  (configurable entry count / byte threshold); log compaction after snapshot.
  - The applier takes a snapshot between two applies once `SnapshotThresholdEntries` entries
    (default 10,000) or `SnapshotThresholdBytes` payload bytes (default 64 MiB) were applied since
    the last one, and only at an entry its own log has stored durably. The stored snapshot is the
    engine's header (format version and the replicated client sessions) followed by the
    application's bytes, so sessions survive compaction and travel with the snapshot. Once it is
    stored, the node drops the log entries it covers. A failed snapshot is logged and retried at
    the next threshold. On start, a node restores the application state and the sessions from
    its stored snapshot and applies the committed entries after it.
  - A leader that no longer holds the entries a follower needs sends its stored snapshot in
    chunks of at most `SnapshotChunkBytes`, one unanswered chunk at a time; the follower answers
    each with the offset it expects next, and a chunk unanswered for a whole heartbeat round is
    sent again. The follower assembles the chunks of one leader, term and snapshot only. With
    the last chunk it stores the snapshot (the answer waits for that write, like an
    AppendEntries success), keeps its log after the snapshot if it holds the snapshot's last entry
    and discards it otherwise, and restores the snapshot in its applier. A follower that has
    already committed the snapshot's last entry reports it done without installing it.
  - A newer snapshot on the leader starts a transfer over, and compacts the entries the follower
    needs next. So a leader's applier puts a due snapshot off from the first chunk a follower
    answers until the follower was sent every committed entry after the snapshot. The wait is
    bounded: it ends once no such follower has made progress for `SnapshotHoldTimeout` (10 s,
    internal), or once the payload bytes applied since the last snapshot, plus 192 bytes for each
    entry past `SnapshotThresholdEntries`, reach `SnapshotThresholdBytes` plus the size of that snapshot. Only the leader's log grows meanwhile.
  - V1 holds a snapshot in memory while it is taken and while a follower assembles it, so a
    snapshot must fit in memory (and below 2 GiB). Streaming through temporary files can come
    later without a wire change.
- Leadership transfer (dissertation §3.10), used on graceful leader shutdown. The leader picks
  the voter with the highest match index (ties go to the lowest NodeId) among those it has not
  heard `Leave`; a leaving node ignores `TimeoutNow`, so leaving voters never pass leadership
  back and forth. The leader stops appending proposals, brings that voter's log up to its own
  and sends it `TimeoutNow`. The target starts an election at once, skipping PreVote, with `leadershipTransfer` set on its `RequestVote`. Proposals
  made meanwhile, local or forwarded, wait. Once the leader steps down they are handled as on any
  follower (forwarded, or `NotLeaderException`); if the transfer has not finished within
  `ElectionTimeoutMin`, it is abandoned and they go ahead.
- Proposals on a follower are forwarded to the known leader (`ForwardProposal`), or fail with
  `NotLeaderException` carrying the leader id if forwarding is disabled or the leader is unknown.
  Forwarding is on by default (`ForwardProposals = true`).
  - The leader proposes the command as its own and answers with `ForwardProposalResult` once its
    state machine has applied it: `Applied` carries the result, which the follower's
    `ProposeAsync` returns. The follower may not have applied the entry yet when it returns.
  - An exception from the leader's `ApplyAsync` is answered with `Failed`, carrying the
    exception's type name and message, and the follower throws `RemoteApplyException` with them.
  - A leader that is not the leader any more answers `NotLeader` with the leader it knows, and the
    follower throws `NotLeaderException` with it. A leader that loses the entry (its outcome is
    unknown) or cannot take it (for example a command too large for one batch) answers `Rejected`.
  - The follower throws `ProposalOutcomeUnknownException` when the answer is `Rejected`, when the
    leader it forwarded to stops being its known leader, or when no answer arrives within the RPC
    message TTL (2 × max election timeout), since the forward or its answer may be lost.
- **Exactly-once apply** (client sessions, after dissertation §6.3, extended for many concurrent
  proposals per client). The transport may duplicate or reorder a `ForwardProposal`, and a caller
  may retry after a lost result, so every proposal carries a `(clientId, seq)` id.
  - **Client id per process start.** Each node process picks a fresh random client id on start, so
    a restarted node (even with FileStorage and the same NodeId) never reuses old sequence numbers.
    The engine assigns `seq` in increasing order. The id and the client's `ackedUpTo` (below) go
    in a small header in front of the command in the log entry's payload; the state machine gets
    an entry holding the command alone.
  - **Window, not high-water mark.** Proposals arrive out of order, so "seq ≤ last applied" would
    skip real writes. Every proposal also carries the client's `ackedUpTo`: the highest seq below
    which the client has received every result. Per client, replicated state keeps that floor plus
    the results of applied seqs above it. Before calling `IStateMachine.ApplyAsync`, the engine
    skips an entry if its seq is in that applied set (and returns the cached result) or if it is
    at or below the floor; a caller still waiting on that entry gets
    `ProposalOutcomeUnknownException`. It drops cached results at or below the floor. The
    replicated floor only ever goes up (the max of the stored floor and the proposal's
    `ackedUpTo`), because reordered proposals can carry an older, lower floor.
  - **How the floor moves.** A seq is *settled* once its `ProposeAsync` call has returned a
    result, or has thrown `ProposalOutcomeUnknownException` and `ProposalRetryWindow` (default
    1 min) has passed without a retry using that id. The client advances `ackedUpTo` past every
    settled seq, so the floor never stalls on a call the caller gave up on. An abandoned proposal
    that commits later lands at or below the floor and is skipped, which matches the "may or may
    not be applied" outcome its caller already got. Settlement follows what the caller saw: a
    call that threw `ProposalOutcomeUnknownException` (for example because its wait was
    cancelled) leaves its seq open even if the entry applies later, and the window counts from
    the end of the last call that used the id. Any other end of a call settles it at once: a
    result, the state machine's exception, or a command that was never proposed
    (`NotLeaderException`, a stopped node). A settled seq is never retried: a retry with its id
    throws `ProposalOutcomeUnknownException` whose `ProposalId` is null, so a retry loop ends.
  - **Expiry by leader time.** The leader stamps every entry it appends with its clock, clamped
    to at least the previous entry's stamp, so a new leader whose clock is behind never makes
    time go backwards. The applier also keeps `clusterTime = max(previous, stamp)`. Sessions
    expire after `ClientSessionTimeout` (default 1 h) of `clusterTime`, so every node expires the
    same sessions at the same log position. Session state is part of snapshots. Startup fails
    unless `ProposalRetryWindow < ClientSessionTimeout`, so a retry within the window always finds
    its session. This assumes no leader's clock runs ahead of real time by more than
    `ClientSessionTimeout − ProposalRetryWindow`: a stamp that far ahead moves `clusterTime` on
    for good (it never goes back), expires sessions early on every node alike, and a retry after
    it may apply a second time. With the 1 h default only a gross clock error matters.
  - `ProposeAsync` that times out or is cancelled throws `ProposalOutcomeUnknownException`: the
    command may or may not be applied. The exception's `ProposalId` names the proposal, and
    retrying with it (`ProposeAsync(command, proposalId, ct)`) within `ProposalRetryWindow` is
    safe: a retry of an applied command returns the first apply's result. Only the node that
    issued an id, in the same run, accepts it (`ArgumentException` otherwise). A retry on a
    follower whose forward of that id still waits for the leader's answer shares that answer
    instead of forwarding again.
- Reads: V1 offers **local reads** of the applied state (possibly stale) plus
  `ReadBarrierAsync()`, which confirms leadership with a quorum heartbeat round and waits until the
  local state has applied up to the leader's commit index at that time (the ReadIndex scheme). A
  leader answers `ReadIndex` only after it has committed an entry in its current term (its
  election no-op), so a new leader never hands out a stale commit index. No
  lease reads in V1 (clock assumptions).
  - **Confirming leadership.** The leader numbers its read rounds. Every `AppendEntries` carries
    the current round (`readRound`) and the follower echoes it in its `AppendEntriesResult`. A
    read fixes the commit index and starts the next round, sent at once to every voter as a
    heartbeat; it is confirmed once a majority of voters, the leader included, has echoed that
    round or a later one. Answers to requests sent before the read arrived do not count. Reads
    that arrive in the same engine step share a round.
  - **Followers and learners** send `ReadIndex` to the leader they know and ask again if no
    answer comes within `ElectionTimeoutMax`. `ReadBarrierAsync` throws `NotLeaderException` when
    no leader confirms the read: the node knows no leader, the leader changes, or the leader
    steps down (a newer term or CheckQuorum) before a majority answers. The caller may retry.

The engine is single-threaded per node (one actor loop over a `Channel<T>` of inputs: inbound
messages, timer ticks, proposals). Time comes from `TimeProvider` so tests can control it. Three
rules keep slow user code and I/O from delaying heartbeats:

- **Separate applier loop.** Committed entries go to a second loop that calls
  `IStateMachine.ApplyAsync` and runs snapshots. A slow apply or a large snapshot never blocks
  elections or heartbeats; the engine only waits for the applier where Raft needs it (e.g.
  `ReadBarrierAsync` waits for the applied index).
- **Storage writes off the loop, behind a durability barrier.** A separate storage writer
  persists term, vote and log entries (with `fsync`). The engine loop hands it a write and keeps
  running, so timers and heartbeats keep firing during a slow disk. Log appends that queue up
  behind a slow write are stored together, with one `fsync`; none counts as durable before that
  `fsync` returns. Any reply that depends on a
  write (a granted vote, an `AppendEntries` success) is queued behind that write and sent only
  once it completes. The leader does not count its own log toward the commit quorum (its own
  match index) until the entries are durable. A term or vote change is applied to in-memory state
  immediately, but no message that reveals it leaves the node before it is durable.
- **Events raised outside the loop.** `LeaderChanged`, `RoleChanged` and `MembershipChanged` are
  raised asynchronously on the thread pool, never from the engine loop, so a handler that blocks
  or waits on `ProposeAsync` cannot deadlock the node. Handlers may see a state that is already
  stale. Events are raised one at a time, in the order the changes happened, so a blocking
  handler delays only later events.

The `CancellationToken` passed to `ApplyAsync` fires only on shutdown. An apply cancelled that way
is retried from the same entry on the next start, so applies must be deterministic and must
either finish or have no effect. An exception thrown by `ApplyAsync` is the command's outcome: the
proposing node's `ProposeAsync` throws it, and the entry counts as applied. The state machine
must throw it on every node alike and leave its state unchanged (for example a
`FormatException` for a malformed command). `ProposeAsync` reports a proposal
whose entry was replaced by another leader's, or that was still waiting when the node stopped,
with `ProposalOutcomeUnknownException`.

### Public API sketch

```csharp
builder.Services
    .AddRaftMq(o =>
    {
        o.ClusterName = "orders";
        o.NodeId = NodeId.FromEnvironmentOrNew(); // stable across restarts when storage persists it
        o.Bootstrap = BootstrapMode.ExpectInitialMembers(3);
    })
    .UseRabbitMq(r => r.ConnectionString = "amqp://guest:guest@localhost:5672")
    .UseFileStorage("/var/lib/orders/raft")
    .UseStateMachine<OrdersStateMachine>();

public interface IStateMachine
{
    ValueTask<ReadOnlyMemory<byte>> ApplyAsync(LogEntry entry, CancellationToken ct);
    ValueTask CreateSnapshotAsync(Stream destination, CancellationToken ct);
    ValueTask RestoreSnapshotAsync(Stream source, CancellationToken ct);
}

public interface IRaftNode
{
    NodeId Id { get; }
    RaftRole Role { get; }          // Follower, PreCandidate, Candidate, Leader, Learner
    NodeId? LeaderId { get; }
    long Term { get; }
    ClusterConfiguration Configuration { get; }
    bool IsLeader { get; }

    Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, CancellationToken ct);
    // Retry-safe variant: re-proposing with the same id never applies the command twice.
    Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, ProposalId id, CancellationToken ct);
    Task ReadBarrierAsync(CancellationToken ct);
    Task LeaveAsync(CancellationToken ct);  // graceful removal, also run on host shutdown

    event EventHandler<LeaderChangedEventArgs>? LeaderChanged;
    event EventHandler<RoleChangedEventArgs>? RoleChanged;
    event EventHandler<MembershipChangedEventArgs>? MembershipChanged;

    RaftNodeStatus GetStatus();                       // snapshot for health checks and dashboards

    // For manual membership mode (AutoMembership = false); they also work with it on.
    Task AddMemberAsync(NodeId node, CancellationToken ct);   // adds as learner, promotes when caught up
    Task RemoveMemberAsync(NodeId node, CancellationToken ct);
}
```

Integrates with `Microsoft.Extensions.Hosting` (node runs as an `IHostedService`),
`Microsoft.Extensions.Options` and `Microsoft.Extensions.Logging`. A non-DI builder
(`RaftNodeBuilder`) exists for console tools and tests.

**Hosting.** `AddRaftMq` registers one node per service collection, configured by `RaftMqOptions`
(cluster name, node id, bootstrap mode, automatic membership, proposal forwarding, metadata,
`LeaveOnShutdown`, `MinVoters`, and every setting in the Timing table plus `MaxBatchBytes`,
`SnapshotChunkBytes` and the snapshot thresholds). The builder it returns chooses the transport
(`UseInMemoryTransport`, `UseRabbitMq`, or `UseTransport(factory)` for plugins), the storage
(`UseInMemoryStorage`, the default, `UseFileStorage(dir)`, or `UseStorage(factory)`) and the state
machine (`UseStateMachine<T>()` or a factory).

- Options are validated when the host starts, and every problem is reported at once
  (`OptionsValidationException`): a cluster name is required, timings are positive,
  `HeartbeatInterval < ElectionTimeoutMin ≤ ElectionTimeoutMax`,
  `StaleNodeTimeout ≥ 2 × max(ElectionTimeoutMax, DiscoveryHeartbeatInterval)`,
  `ProposalRetryWindow < ClientSessionTimeout`, `MinVoters ≥ 1`, and metadata stays within the discovery limits.
  When the node starts (also through `RaftNodeBuilder`), a full `AppendEntries` batch and a
  base64-encoded snapshot chunk, plus room for the envelope, must fit the transport's
  `MaxMessageSize`, or the start fails naming the setting to lower.
- The hosted service starts the node in `StartAsync`, so a node that cannot start stops the host.
  On shutdown it calls `LeaveAsync` if `LeaveOnShutdown` says so (default `null`: leave when the
  storage is not durable, stay a member when it is; never when the node is the only voter, which
  cannot leave; a failed leave is logged and the node stops as a member), then disposes the node.
- With `UseFileStorage`, the host keeps the node id in a `node-id` file in the storage directory
  (atomic replace). On start a stored id wins over `RaftMqOptions.NodeId`; with neither, the host
  checks that the storage is empty and stores a new id. Every id, a replacement node's too, is
  stored **before** its node starts, so a restarted process resumes as the replacement, never as the removed id.
  `UseStorage(factory)` keeps no id: the application must give a stable `NodeId` itself.
- `IRaftNode` resolved from the container always talks to the node the host runs now, and raises
  the events of every node it runs. When a node gives up its identity (removed, bootstrap timed
  out, cluster dissolved), the host starts a **new** node with a new id, a new transport, the same
  storage location (wiped) and a **new** state machine instance, which joins like any new node; a
  failed start is retried with backoff. The old state machine is disposed: it holds the old
  identity's state, and the new node rebuilds its state from the cluster's log and snapshots.
  `IStateMachineAccessor<T>.Current` gives the current instance. A node that stopped after a
  failure, or that the application told to leave with `LeaveAsync`, is not replaced.

A ready-made `KeyValueStateMachine` ships in the core package for demos, tests, and simple use.
It is useful enough to ship rather than keep in the sample.

### Storage

`IRaftStorage` persists current term, voted-for, log entries and the latest snapshot. Raft's
safety depends on these surviving a restart.

- `InMemoryStorage`: for tests and the sample. A node using it forgets its term, vote and log on
  a restart, so it should rejoin as a **new** node (new NodeId). Restarting it under the same NodeId
  can break Raft safety: it may vote twice in one term or lose entries it acknowledged. This is a
  documented limitation, not enforced by the engine.
- `FileStorage`: append-only segment files plus a small metadata file, `fsync` on term/vote change
  and before acknowledging AppendEntries (configurable `FlushMode` for people who accept the risk).
  `FlushMode.Always` (default) forces every write to disk; `FlushMode.MetadataOnly` still forces
  term, vote, configuration and snapshots but leaves log writes to the OS cache, so a power loss
  can lose acknowledged entries. Every log record has a CRC-32C; on open, a torn or damaged record
  at the end of the last segment is cut off with everything after it, and damage anywhere else
  fails the open (it would lose acknowledged entries). The metadata file and snapshots are replaced
  by write-to-temp, `fsync`, rename and directory `fsync`, and a wipe is atomic. One directory
  belongs to one node (a lock file stops a second open). The node id is not stored there: the
  application gives the node the same id on every start.

Other backends (SQLite, RocksDB) are out of scope for V1.

## Discovery and membership

Discovery tells the cluster which nodes **exist**. Membership is the Raft configuration, which
decides who **votes**. Discovery never changes votes directly; it only feeds the leader, which
changes membership through the Raft log. This keeps auto-discovery from ever breaking Raft safety.

### Node lifecycle

```
start ─► Discovering ─┬─ bootstrap (member of the initial set) ──────────► Voter
                      └─ join (cluster already exists) ─► Learner ─► promoted ─► Voter

Voter ── silent for StaleNodeTimeout ─► Learner (demoted) ── still silent ─► removed
Voter or Learner ── LeaveAsync / shutdown ─► Leaving ─► removed ─► stopped
removed ─► wipe storage, stop ─► host starts a new node with a new NodeId ─► Discovering
```

1. **Announce.** On start a node broadcasts `Announce {nodeId, version, startedAt, metadata}` on
   the control channel and then sends a `Heartbeat` every `DiscoveryHeartbeatInterval`
   (default 1 s). Metadata is free-form key/values from the app (e.g. host, zone).
   A node that hears a node it did not know yet broadcasts its `Announce` again with its next
   heartbeat (at most once per interval), so nodes that missed an `Announce` or started later
   still learn each other's metadata. Each node keeps a table of the nodes it heard (id,
   incarnation, term, leader flag, version, start time, metadata, first and last seen), whether or
   not they are members. Discovery messages reveal the sender's term, so like Raft messages they
   wait for the latest term-and-vote write. A **passive observer** (the dashboard) receives the
   control channel and keeps the same table but never sends, so no node ever sees it or counts it
   as a node; it learns a node's version and metadata only from an `Announce` it receives.
   Since anyone who can publish on the control channel can invent node ids, the table holds at
   most 1024 nodes (it drops the one heard longest ago) and ignores an `Announce` with more than
   64 metadata entries or 8192 characters of metadata; the builder rejects such metadata.
2. **Join.** A leader that sees an `Announce` or `Heartbeat` from an unknown node, whose id is not
   tombstoned (see below), appends a configuration entry adding it as a **learner** (non-voting). The learner receives log entries
   or a snapshot. Only a node that is discovering (empty incarnation) or already of the leader's
   incarnation is added: a node of another incarnation formed a cluster of its own, which only
   split-bootstrap detection (below) may merge. While another configuration change is not
   committed yet, the leader adds the node on one of its next heartbeats. A new leader also
   promotes the learners it inherited once it hears them.
3. **Promote.** When the learner's match index is within `PromotionLag` entries of the commit
   index (default 100) for one full election timeout (the longest, `ElectionTimeoutMax`), the
   leader appends an entry promoting it to voter. Caught up also means the learner answered the
   leader within the shortest election timeout and is not being probed or sent a snapshot, so a
   learner that is down is never promoted however short the log is.
4. **Graceful leave.** `LeaveAsync` (and host shutdown) broadcasts `Leave`, and again with every
   discovery heartbeat until the node is removed, so a lost `Leave` or a leader change does not
   stall it. If the node is leader it first transfers leadership; if the transfer fails, it
   removes itself (and steps down once that commits, as below). The leader removes the node via
   the log, tombstoning its id, before any promotion it has pending; a `Leave` from a node of its
   incarnation that is not a member is tombstoned too, so automatic membership never adds it.
   The leaving node waits (bounded by `LeaveTimeout`) for the `Removed` message the leader sends
   once that entry commits (or learns of the commit from the log), then wipes its storage and
   stops like any removed node. If `LeaveTimeout` passes first, the node gives up leaving, stays a
   member and `LeaveAsync` throws `TimeoutException`. The leader forgets a leaver it has not heard
   for 2.5 discovery heartbeat intervals, so a node that gave up (or crashed) is not removed long
   after; only a leader that heard it just before it gave up may still remove it. The only voter of a cluster cannot leave
   (`LeaveAsync` throws), and a node still discovering has no cluster to leave: it wipes its
   storage and stops at once.
5. **Stale removal.** The leader tracks the last time it heard from each member (discovery
   heartbeat or any Raft response). A voter silent for `StaleNodeTimeout` (default 30 s, must be
   at least twice the longest election timeout and the discovery heartbeat interval) is demoted to learner; a learner silent for the same timeout is removed.
   Demoting first means a node that comes back quickly re-promotes without a snapshot.
   A demoted node's clock starts again at its demotion, so it gets a full `StaleNodeTimeout` as a
   learner before it is removed, and the leader promotes it again as in step 3 once it answers
   and has caught up.
   A new leader has no last-seen history, so it starts every member's last-seen time at its own
   election time: every member gets a full `StaleNodeTimeout` after a leader change.
   The leader demotes or removes one node at a time (lowest NodeId first, stale voters before
   stale learners), each as an ordinary configuration change. Stale removal is part of automatic
   membership: in manual mode (below) the leader never demotes or removes anyone on its own.
   `StaleNodeTimeout` must be longer than the longest election timeout and the discovery
   heartbeat interval.

Rules that keep this safe:

- **One configuration change at a time.** The leader never appends a new configuration entry
  until the previous one is committed (single-server changes, dissertation §4.1, including the
  fix of committing a no-op entry in the new term before any configuration change), and each
  entry adds, removes, promotes or demotes one node. A configuration entry takes effect on each
  node as soon as that node appends it, committed or not, and is undone if a new leader replaces
  the entry. Snapshots carry the configuration as of their last entry.
- **Learners** receive the log (or a snapshot) like followers but never vote, never start
  elections and never count toward a majority: commit, CheckQuorum and read rounds count voters
  only.
- **A leader that removes or demotes itself** keeps leading until that entry commits, without
  counting itself toward majorities, then steps down so the remaining voters elect a leader
  (dissertation §4.2.2). A node that the last configuration entry in its log removed or demoted
  from voter may still start elections while it does not know that entry to be committed; otherwise a leader
  that stepped down before its removal reached the others would leave a cluster that can never
  elect a leader (its longer log refuses them its vote). Votes are always counted among the voters
  of the candidate's configuration in effect, so this does not weaken safety.
- **Minimum size floor.** Neither demotion nor removal ever takes the voter count below `MinVoters`
  (default 3, or the initial size if smaller). The initial size is the size of the set the node's
  bootstrap mode forms (`n` for `ExpectInitialMembers(n)`, 1 for `Single`); each node applies the
  floor it computes when it leads. Below the floor, stale nodes stay as voters and the leader
  reports `Degraded` (`RaftNodeStatus.IsDegraded`, which the health check maps to Degraded).
  This prevents a slow broker outage from shrinking the cluster to a single node that then
  believes it alone is the majority. The simulation suite runs slow outages, cutting nodes off
  the broker one at a time, and checks that no node's configuration has fewer voters than the
  floor.
- **Removal needs a quorum of the current configuration**, like any entry. A leader cut off with a
  minority cannot remove anyone; CheckQuorum makes it step down.
- **Removed NodeIds never return.** The replicated configuration keeps a set of **tombstoned**
  NodeIds (every id ever removed), so it survives leader changes. The leader never adds a
  tombstoned id back. A removed node usually cannot learn of its removal from the log, because a
  configuration takes effect when appended and the leader stops replicating to it (dissertation
  §4.2.2). So once the removal entry **commits**, the leader sends `Removed` to that node. Every
  node answers any later Raft message from an id that its committed configuration tombstones
  with `Removed` and otherwise ignores it (no term change, no vote), and the leader answers that
  id's discovery heartbeats the same way, since a removed learner sends no Raft messages.
  `Removed` is sent only for committed removals, so a removal that is later truncated never makes
  a node wipe itself. On `Removed` (or on learning that its own removal committed, if it gets that
  far) the node stops voting, **wipes its storage** (term, vote, log, snapshot and configuration)
  and stops: its calls fail with an error saying it was removed. Its transport and state machine
  hold its old identity, so the node does not restart itself: the hosted service (or the
  application) starts a **new** node with a **new** NodeId and empty state, which joins as any new
  node does, so nothing from its old identity carries over. This avoids the known hazard of a
  removed server disrupting elections. Tombstones are pruned only by a later spec (they are 16
  bytes each; V1 keeps them all).
- **`AutoMembership` can be turned off** (`Manual` mode): discovery still reports nodes, and the
  app calls `AddMemberAsync` / `RemoveMemberAsync` itself. Both run on the leader only (a
  follower throws `NotLeaderException` naming the leader) and are idempotent, so any failure can
  be retried. `AddMemberAsync` adds the node as a learner, then promotes it as in step 3 above,
  and completes when the configuration that makes it a voter commits (at once if it already is
  one). `RemoveMemberAsync` completes when the configuration without the node commits (at once if
  it is not a member); the only voter cannot be removed. While another configuration entry or the
  leader's first entry of its term is uncommitted, or a leadership transfer runs, either call
  throws `MembershipChangeInProgressException`. If the leader stops leading before the change
  commits, the call throws `NotLeaderException`: the change may or may not take effect, and the
  caller retries on the new leader. `MembershipChanged` is raised on every node whenever the
  configuration in effect there changes (on append, and again if the entry is replaced).

### Bootstrap (forming the first configuration)

Bootstrapping is the one point where auto-discovery could create two clusters: nodes that start
together can see different sets of announcers, because the transport may lose or reorder messages.
If two nodes fixed different initial configurations, two majorities with no node in common could
each elect a leader in the same term. Strategies, chosen by `BootstrapMode`:

| Mode | Use |
|---|---|
| `ExpectInitialMembers(n)` (default, n = 3, D-3) | Production. Protocol below. |
| `Single` | Dev and tests with exactly one node. Bootstraps immediately as a one-node cluster. |

`ExpectInitialMembers(n)` is a two-phase handshake on the control channel:

1. **Propose.** While discovering, each node includes its *proposed set* in every `Announce` and
   `Heartbeat`: the `n` lowest NodeIds among itself and the discovering nodes (empty incarnation)
   it has heard within the last 5 discovery heartbeat intervals, or nothing until it has seen `n`.
   The proposal may change as announcers appear or fall silent; a node that stopped (or abandoned
   its identity, step 4) drops out of the others' proposals once it falls silent.
2. **Lock.** A node that is a member of its proposed set `S`, and whose latest `Announce` or
   `Heartbeat` from **every** other member of `S` (heard within the same window) proposes exactly
   `S`, **locks** `S`: it persists the lock and then broadcasts `BootstrapLock(S)`. A node locks
   **at most one set, ever**; after locking it stops changing its proposal and repeats `S` as its
   `lockedSet` in every heartbeat (even after it commits), since a single lock message may be lost.
   **Prefer locked sets:** a node that has not locked yet and sees `BootstrapLock(S)` (or a
   heartbeat's `lockedSet`) from a member of a set it belongs to keeps proposing `S` while it
   still hears that member, even if a lower NodeId appears later. If it has seen locks for several
   such sets, it proposes the one whose sorted NodeIds are lowest (lexicographic order), so every
   node breaks the tie the same way.
3. **Commit.** A node commits `S` as its initial configuration only after its own lock is stored
   and it has received `BootstrapLock(S)` (or a heartbeat locking `S`) from every other member of
   `S`. It stores `S` and its incarnation before it handles any Raft message. From then on `S`
   never changes except through the Raft log. Its `incarnation` is the hash of `S`. A node locked
   on `S` that sees a leader heartbeat with incarnation `hash(S)` also commits `S` right away: a
   leader with that incarnation proves every member locked `S`, even if this node lost some of
   their lock messages.
4. **Abandon the identity, never the lock.** A node that has not committed within
   `BootstrapTimeout` (default 30 s) **of locking** (or of starting, if it starts with a stored
   lock) wipes its storage and stops, like a removed node: its calls fail with an error saying the
   bootstrap timed out, and the hosted service (or the application) starts a new node with a new
   NodeId, which starts discovery again. A node that has not locked has promised nothing, so it
   waits as long as it takes: nodes may be started minutes apart. Abandoning is always safe: the
   old id behaves exactly like a crashed node and never votes again. Simply unlocking would not be
   safe, because other members may already have received the lock and committed `S`. If they did,
   the cluster runs with that member missing. With the defaults (n = 3, `MinVoters` = 3) the dead
   id is not demoted until a replacement voter has been promoted, which in practice is the
   abandoning node coming back under its new id; the cluster never shrinks to 2 voters.

Two different sets can never both commit with a shared member, because that member would have to
lock both. Every Raft message carries the incarnation, and nodes drop Raft messages from another
incarnation, so even a disjoint second set (possible only under heavy message loss, e.g. nodes
1–3 and 4–6 never hearing each other) cannot interfere with the first.

That disjoint case is still a split cluster for the application, so it is detected: leaders
broadcast their incarnation, and the set it hashes (`incarnationSet`), in every discovery
heartbeat. Of two clusters of the same name, the one whose set sorts **last** gives way, by the
same order as the bootstrap tie-break (sorted NodeIds compared lexicographically; for disjoint sets
this is the set holding the lower NodeId first). Its leader decides through its own log: it
holds new proposals (they wait, as during a leadership transfer) and appends a `Dissolve` entry
naming the other incarnation. When that entry commits, the leader sends every member the new
commit index at once, and the decision is made at the entry's log position when each member
applies it: if no **application command** has been applied before it (any `Command` entry counts,
even one the client sessions skip as a duplicate; configuration, no-op and session-housekeeping
entries don't), every member that applies the committed `Dissolve` gives up its identity like a
removed node: it wipes its storage and stops, its calls fail with an error saying its cluster
dissolved, and the hosted service (or the application) starts a new node with a new NodeId, which
joins the other cluster through discovery like any new node. If an application command was
applied, `Dissolve` has no effect, the cluster resumes accepting proposals, every member logs a
`SplitBootstrap` error with both incarnations, `RaftNodeStatus.SplitBootstrapIncarnations` lists
the other incarnation, and the health check reports `Unhealthy`; the fix is left to the operator.
Members never act on the leader's say-so alone, only on a committed entry. A rejected `Dissolve`
records `SplitBootstrap(otherIncarnation)` in replicated state (snapshots carry it, with whether a
command was applied), and the leader never appends `Dissolve` again for an incarnation already
recorded, nor while a `Dissolve` in its log is undecided, so proposals are not paused over and over.

A member that had not replicated up to a committed `Dissolve` (a learner, or a slow or
partitioned follower) can't get it from anyone once its peers have wiped. The general rule covers
it: a node that has had no leader of its own incarnation for `StaleNodeTimeout`, while it sees a
leader of another incarnation of the same cluster name whose set sorts before its own, gives up its
identity (wipes storage and stops, as above; the host starts a new node with a new NodeId, which
joins that cluster). This is safe for the same reason as at bootstrap: the old id behaves like a
crashed node. The rule applies only to a node that has applied **no** application command, holds
none in its log, and holds no `SplitBootstrap` record. A node that has applied one knows that entry
is committed and comes before any later `Dissolve`, so that `Dissolve` would be rejected and its
cluster still exists; it waits for its own leader instead of leaving a data-holding cluster short of
a voter. A command in the log that is not applied counts too: after a restart a node does not know
the commit index, so it can't tell whether its cluster committed the command, and wiping a voter
that holds committed entries could leave its cluster without a quorum. Such a member, cut off
for `StaleNodeTimeout` while it hears the other leader, can't decide alone whether its cluster still
runs or dissolved without it (its peers may have wiped after a `Dissolve` that overwrote its
uncommitted command), so it reports the split instead: it lists the other incarnation in
`RaftNodeStatus.SplitBootstrapIncarnations` and logs a `SplitBootstrap` error until it hears a
leader of its own incarnation again, and an operator resolves it. Every split is then either
resolved or reported.

Nodes that are not members of a committed set wait for a leader and join as learners. Any node
with a persisted configuration (FileStorage) skips bootstrap and resumes. A node that has not
locked and sees a heartbeat from an existing leader (whose `incarnationSet` hashes to its
incarnation and does not hold the node) joins instead of bootstrapping: it stores that set as its
initial configuration with the leader's incarnation, as the members did, so it follows the
leader's log from the start, and it accepts Raft messages of that incarnation from then on. A
node that has locked a set never joins another incarnation; it commits its set or abandons its
identity. Until a node commits or joins, its incarnation is empty and it drops every Raft
message. The simulation suite covers concurrent starts of `n`, `n + 1` and `2n` nodes under
message loss, reordering and crashes during bootstrap. It checks that no two committed sets share
a node, that every disjoint split is detected and reported, and that concurrent starts
**eventually** commit a configuration (liveness). A further case rejects `Dissolve` and then
partitions one member, and checks that the member never gives up its identity.

### Timing

Defaults, all configurable, chosen for a broker hop of ~1–10 ms:

| Setting | Default |
|---|---|
| `HeartbeatInterval` (leader → followers) | 150 ms |
| `ElectionTimeout` (randomized range) | 1000–2000 ms |
| `DiscoveryHeartbeatInterval` | 1 s |
| `BootstrapTimeout` (from locking a bootstrap set to committing it) | 30 s |
| `StaleNodeTimeout` | 30 s |
| `LeaveTimeout` (from `LeaveAsync` to being removed; checked with each discovery heartbeat) | 10 s |
| `ClientSessionTimeout` (idle time, in cluster time, before a client session expires) | 1 h |
| `ProposalRetryWindow` (how long after an unknown outcome a retry with the same id is safe; must be shorter than `ClientSessionTimeout`) | 1 min |
| RPC message TTL | 2 × max election timeout |

These are starting points; the E2E suite will measure failover time against
RabbitMQ and the defaults will be tuned before 1.0.

## Security

V1 relies on the broker for authentication and transport encryption: TLS and credentials are
passed through to the broker client, and the cluster should run on a dedicated vhost/ACL. Anyone
who can publish to the cluster's exchanges can impersonate a node; the spec states this plainly in
the docs. Optional message signing (HMAC with a shared cluster key) is deferred (D-6).

## Observability

- `ILogger` categories per component: `RaftMq.Engine.*` (node loop, applier, event dispatcher;
  membership, bootstrap and leave are logged by the node loop), `RaftMq.Discovery`,
  `RaftMq.Serialization.*` (dropped inbound messages), `RaftMq.Hosting` and `RaftMq.Transport.*`.
  Elections, role changes and membership changes at Information; per-message traffic (each
  message sent and received) at Trace. Drops by the inbound filter (another protocol version or
  cluster, malformed) warn once per sender and reason, and at most 10 times a minute in all;
  repeats go to Debug. Event ids are unique per assembly.
- `System.Diagnostics.Metrics` meter `RaftMq` (`RaftMqDiagnostics.MeterName`). A node started by the
  hosted service uses the application's `IMeterFactory`; `RaftNodeBuilder.UseMeterFactory` sets one
  otherwise, and without one nodes share a process-wide meter. Every measurement is tagged
  `raftmq.cluster` and `raftmq.node`:
  - gauges `raftmq.node.term`, `raftmq.node.role` (1 for the node's role and 0 for the others,
    tagged `raftmq.role`), `raftmq.log.commit_index`, `raftmq.log.applied_index`,
    `raftmq.log.last_index` and `raftmq.log.entries` (log size: entries after the snapshot);
  - counters `raftmq.messages.sent`, `raftmq.messages.received` (tagged `raftmq.message.type`,
    such as `append_entries`) and `raftmq.messages.dropped` (tagged `raftmq.drop.reason`:
    `malformed`, `version_mismatch`, `foreign_cluster`, `discovering`, `other_incarnation`,
    `queue_full`, `send_failed`; and the message type where it is known); `raftmq.elections`
    (elections the node started as a candidate);
  - histogram `raftmq.proposal.duration` in seconds, from the call to the outcome, tagged
    `raftmq.proposal.outcome` (`applied`, `failed` when the state machine threw, `not_leader`,
    `unknown`). Proposals that fail before reaching the node's loop (too large, cancelled, no
    leader known with forwarding off) are not recorded.
- `ActivitySource` `RaftMq` (`RaftMqDiagnostics.ActivitySourceName`) for proposals, so
  OpenTelemetry users get traces for free. `raftmq.propose` runs from the call until its outcome,
  as a child of the caller's current activity, with the events `raftmq.forwarded` (on a follower,
  with the leader), `raftmq.appended` (log index and term) and `raftmq.committed`; its end is the
  apply. A leader traces a forwarded proposal as `raftmq.propose.forwarded` (kind Server), a new
  trace correlated by the `raftmq.proposal.id` tag: the wire does not carry trace context in V1.
  A failed proposal's activity has status Error and the tag `error.type`.
- `IRaftNode.GetStatus()` returns a snapshot DTO (role, term, leader, indexes, configuration,
  degraded and split-bootstrap state) used by health checks and the sample dashboard; members'
  last-seen times are in `IRaftNode.DiscoveredNodes`.
- An `IHealthCheck` (`services.AddHealthChecks().AddRaftMqHealthCheck()`), for the hosted node (or
  else the registered `IRaftNode`), reporting:
  - **Unhealthy** when the node has not started, stopped after a failure, left the cluster, or
    runs beside another cluster of the same name after a split bootstrap (`SplitBootstrap`);
  - **Degraded** when the leader keeps a stale voter because of `MinVoters`
    (`RaftNodeStatus.IsDegraded`), the node knows no leader, it is still discovering, or the host
    is replacing a node that gave up its identity;
  - **Healthy** otherwise, with role, term, leader, member counts and indexes in the data.
  A leaderless spell during an election shows as Degraded, so liveness probes should fail only on
  Unhealthy.

## Capability map

| Module id | Responsibility | Depends on |
|---|---|---|
| `transport-contract` | `ITransport`, envelope, serializer abstraction, conformance test suite | — |
| `transport-inmemory` | In-process transport with fault injection (loss, delay, duplication, partitions) | transport-contract |
| `raft-engine` | Election, replication, commit, snapshots, storage abstraction, in-memory + file storage | transport-contract |
| `membership` | Discovery protocol, bootstrap, learners, auto join/leave/stale removal | raft-engine |
| `hosting` | DI registration, options, hosted service, health check, metrics/tracing | raft-engine, membership |
| `transport-rabbitmq` | RabbitMQ plugin | transport-contract |
| `sample` | Sample node + web dashboard | hosting, transport-rabbitmq |

Build order: transport-contract → transport-inmemory, raft-engine → membership → hosting →
transport-rabbitmq → sample. Per the spec-driven workflow these can get their own module specs
under `spec/` if this document grows too large; for V1 this single spec is the source of truth.

## Tech Stack

- **.NET 11** (released 2026-11-10, STS) and **C# 15**. Library packages
  multi-target `net10.0;net11.0` so consumers on the current LTS can use them (already set up this
  way in the solution skeleton); samples and tests target `net11.0` only (D-1).
- SDK pinned in `global.json` (`rollForward: latestFeature`).
- Central Package Management (`Directory.Packages.props`) and a shared `Directory.Build.props`.
  Already in place from the skeleton: nullable enabled, analyzers at `latest-recommended`,
  deterministic builds, SourceLink, warnings as errors locally and in CI, `IsAotCompatible` plus
  trimming analyzers on library projects, and the public API analyzer (added in T01).
- Dependencies (core): `Microsoft.Extensions.{DependencyInjection,Hosting,Options,Logging}.Abstractions`,
  System.Text.Json (in the BCL, D-5). RabbitMQ plugin: official `RabbitMQ.Client` 7.x (async API).
- Sample: ASP.NET Core with Blazor (interactive server) + SignalR for live updates.
  Blazor over a JS framework so the whole repo stays C#.
- Tests: xUnit v3, `Microsoft.Extensions.TimeProvider.Testing` (`FakeTimeProvider`),
  Testcontainers for .NET (`Testcontainers.RabbitMq`). Assertions with **FluentAssertions** 8 (D-11). Its Xceed
  license lists "developing or testing open-source software or open-source projects" as free
  non-commercial use, and it is a test-only dependency that never ships in the packages.

## Commands

```bash
dotnet restore
dotnet build -c Release
dotnet test --solution RaftMq.CI.slnf -c Release        # what CI runs (excludes E2E)
dotnet test --project tests/RaftMq.E2ETests -c Release   # local only, needs Docker
dotnet pack -c Release -o artifacts/packages
dotnet format --verify-no-changes                          # lint
docker compose -f samples/docker-compose.yml up -d         # RabbitMQ for the sample
dotnet run --project samples/RaftMq.Samples.Dashboard
```

Matches the solution skeleton (PR #6): SDK 11.0.100 pinned in `global.json`, Microsoft.Testing.Platform
as the test runner, and CI testing through `RaftMq.CI.slnf`, which leaves out the E2E project.

## Project Structure

```
RaftMq.slnx                           solution (new XML format)
RaftMq.CI.slnf                        solution filter CI tests through (no E2E project)
global.json, Directory.Build.props, Directory.Packages.props
src/
  RaftMq.Core/                        core: engine, membership, storage, hosting, InMemory transport
  RaftMq.Transport.RabbitMQ/          RabbitMQ transport plugin
tests/
  RaftMq.Core.Tests/                  unit + deterministic simulation tests (CI)
  RaftMq.IntegrationTests/            multi-node clusters over InMemory transport (CI)
  RaftMq.Transport.Conformance/       shared ITransport contract tests (library, not a test run)
  RaftMq.Transport.RabbitMQ.Tests/    plugin unit tests + conformance against RabbitMQ (see Testing)
  RaftMq.E2ETests/                    Testcontainers, real RabbitMQ (local only, not in RaftMq.CI.slnf)
samples/
  docker-compose.yml                  RabbitMQ with management UI
  RaftMq.Samples.Node/                worker process: one Raft node + KeyValueStateMachine
  RaftMq.Samples.Dashboard/           web dashboard: spawn/stop/kill nodes, live cluster view
spec/                                 this spec, later module specs
docs/                                 user docs (getting started, plugin authoring, protocol)
```

The InMemory transport lives inside the core package (it is small, useful for users'
own tests, and keeps the package count down) rather than a separate `RaftMq.Transport.InMemory` package.
Future plugins follow `RaftMq.Transport.<Broker>` (e.g. `RaftMq.Transport.Kafka`), matching the
solution skeleton (PR #6). `RaftMq.IntegrationTests`, `RaftMq.Transport.Conformance`,
`RaftMq.Transport.RabbitMQ.Tests` and the sample projects are new and get added as the work starts.

### NuGet packaging

- Package ids `RaftMq.Core` and `RaftMq.Transport.RabbitMQ`, no owner prefix (D-8). Checked on
  2026-12-09: no package with an id starting `RaftMq` exists on nuget.org. No ID prefix reservation (owner's
  choice); the ids are claimed by the first publish.
- Versions are computed automatically in CI with release-please (D-12). Squash-merged
  Conventional Commit PR titles drive the bump: `fix:` → patch, `feat:` → minor, `feat!:` /
  `BREAKING CHANGE` → major (minor while below 1.0). release-please keeps a "chore: release X.Y.Z"
  PR open that bumps `VersionPrefix` in `Directory.Build.props` and `CHANGELOG.md`; merging it tags
  `vX.Y.Z`, creates the GitHub release and publishes the packages. A `Release-As: x.y.z` commit
  footer forces a version. Releases start at 0.1.0; `0.x` marks pre-1.0 (no public `-alpha`
  releases). CI builds that are not releases produce artifacts only, versioned
  `X.Y.Z-pr.<PR>.<run>` on PRs and `X.Y.Z-ci.<run>` on `main`.
- Packages include README, icon, license expression `MIT`, SourceLink, `.snupkg` symbols, and
  package validation (`EnablePackageValidation`) against the previous release once 1.0 ships.
- Publishing to nuget.org from the release workflow via NuGet Trusted Publishing (OIDC, no long-lived
  API key). CI owns the workflow; this spec only fixes the requirement.

## Code Style

`.editorconfig` already exists and wins. Conventions on top of it:

- File-scoped namespaces, `sealed` by default, `internal` by default; public surface is deliberate
  and covered by the public API analyzer (`PublicAPI.Shipped.txt` / `Unshipped.txt`).
- Async all the way, `ValueTask` on hot paths, every async API takes a `CancellationToken`.
- No static mutable state; time via `TimeProvider`, randomness via an injected `Random` seed so
  simulations are reproducible.
- Raft state transitions are pure where possible: the engine core takes an input and returns
  state + outgoing messages, so it can be tested without any transport.

```csharp
namespace RaftMq.Engine;

internal sealed partial class RaftStateMachine
{
    public StepResult Step(RaftInput input, DateTimeOffset now) => input switch
    {
        RequestVote rv when rv.Term < _term => Reply(rv.From, new RequestVoteResult(_term, Granted: false)),
        RequestVote rv => HandleRequestVote(rv, now),
        AppendEntries ae => HandleAppendEntries(ae, now),
        ElectionTimerElapsed => StartPreVote(now),
        _ => StepResult.None,
    };
}
```

## Testing Strategy

| Level | Project | Runs in | What it proves |
|---|---|---|---|
| Unit | `RaftMq.Core.Tests` | CI | Engine transitions per Raft rule, envelope/serializer, options validation, discovery state machine |
| Deterministic simulation | `RaftMq.Core.Tests` | CI (fixed seeds) + nightly and weekly, only when `main` changed since the last run (10,000 fresh random seeds per simulation, Linux) + local, on demand (random seeds: `RAFTMQ_SEEDS=<count>`; `RAFTMQ_SEED=<n>` replays one) | Clusters of 3–7 nodes over the fault-injecting InMemory transport with `FakeTimeProvider`: random loss, delay, duplication, reordering, partitions, crashes, joins and leaves, concurrent bootstrap of `n`, `n + 1` and `2n` nodes, and removed nodes coming back. After every step, invariants are checked: at most one leader per term, log matching, leader completeness, state machine safety, committed entries never lost, no proposal id applied twice, and none skipped unless it was applied before or its caller already got a result or an outcome-unknown error. A failing seed is printed and replayable. |
| Integration | `RaftMq.IntegrationTests` | CI | Real hosted nodes (DI, hosted service, file storage in temp dirs) over InMemory transport: bootstrap modes, auto-join, graceful leave, stale removal, leader transfer, snapshot install. |
| Transport conformance | `RaftMq.Transport.Conformance` + per-plugin test project | CI: InMemory on all OSes; RabbitMQ on the Linux leg against a GitHub Actions `services: rabbitmq` container (D-4) | Every plugin passes the same contract tests (addressing, isolation, broadcast, reconnect, second process with the same NodeId rejected). |
| E2E | `RaftMq.E2ETests` | Local only (excluded from `RaftMq.CI.slnf`) | Testcontainers RabbitMQ, 3–5 node processes: cluster forms, leader killed → new leader within target time, broker restart → cluster recovers, nodes added and removed under load, no committed write lost. |

Coverage target: 85 % line coverage on `RaftMq.Core` reported in CI, not a hard gate
until the engine stabilizes. The Linux leg collects coverage for the CI tests and the RabbitMQ
transport tests, and the `Build and test (linux)` job summary shows it per assembly (tests, samples
and the conformance library left out); `RaftMq.Core` below 85 % adds a warning annotation, not a
failure. The merged Cobertura file and an HTML report are in the `test-results-linux` artifact,
under `coverage/`. The `.gitignore` already anticipates Stryker; mutation testing on the
engine runs locally on demand, not per PR. The only scheduled jobs are the random-seed
simulations, each kept under an hour: nightly (`.github/workflows/nightly-simulation.yml`, the
consensus and bootstrap simulations and the split-bootstrap simulation in two parallel jobs) and
weekly (`.github/workflows/weekly-simulation.yml`, the slow broker outage simulation). Each skips
a run when `main` has not changed since its last one.

## Sample app

Two projects plus a compose file. RabbitMQ is assumed to run in Docker
(`samples/docker-compose.yml`: `rabbitmq:4-management`, ports 5672 and 15672).

- **`RaftMq.Samples.Node`**: a console worker hosting one node with `KeyValueStateMachine`,
  RabbitMQ transport and in-memory storage (file storage via flag). It exposes a tiny local HTTP
  control endpoint on `127.0.0.1` (status, key/value reads and writes, leave, and a "pause network"
  chaos switch that drops every inbound and outbound message to simulate a partition while the
  process and its broker connection stay up). With file storage the node keeps its id in the
  storage directory and does not leave on shutdown by default, so it can restart as the same member.
  Options and endpoints are listed in `samples/README.md`.
- **`RaftMq.Samples.Dashboard`**: an ASP.NET Core Blazor app that
  - **starts a cluster** with one button that spawns the 3 nodes `ExpectInitialMembers(3)` waits for;
  - **spawns** further node processes (`dotnet RaftMq.Samples.Node.dll --cluster demo ...`) and tracks
    them; buttons per node: graceful stop, kill (hard crash), pause/resume network;
  - **monitors** the cluster by joining the control broadcast as a passive observer (never a
    member) and polling node status endpoints; pushes updates over SignalR;
  - shows a node table (id, role, term, leader, commit/applied index, last heartbeat, state:
    learner/voter/stale), a membership timeline, an event log (elections, joins, removals), and a
    simple key/value form that writes through any node and shows replicated values on all nodes.
  - Optionally links to the RabbitMQ management UI to show the queues the cluster created.

Nodes run as child processes of the dashboard (D-9), because kill and pause are realistic only
with process isolation. Each node gets a new id, a free control port on `127.0.0.1` and
`--parent-pid` with the dashboard's process id, so it stops when the dashboard exits even if the
dashboard crashes. Graceful stop calls the node's `POST /leave`; if the leave fails the node keeps
running and the dashboard shows why, and a node that has left but not exited after a stop timeout
(30 s) is killed. When the dashboard stops, it kills every node process still running.

## Boundaries

- **Always:** keep the core broker-agnostic (no broker types in `RaftMq.Core`); route every membership
  change through the Raft log; add or update a simulation invariant when fixing a consensus bug;
  run unit + integration tests before pushing; update this spec before changing a behavior it
  defines.
- **Ask first:** changing the wire envelope or bumping protocol version; adding a NuGet dependency
  to a library package; changing default timings or `MinVoters`; adding a new broker plugin;
  changing CI workflows.
- **Never:** rely on broker delivery guarantees for Raft correctness; let discovery change votes
  directly; reuse a removed NodeId; skip or weaken a failing simulation/invariant test to get CI
  green; commit broker credentials.

## Success Criteria (V1 release)

1. Three sample nodes on a local RabbitMQ form a cluster with `ExpectInitialMembers(3)` and elect a
   leader within 5 s of the last one starting, without any peer configuration.
2. Killing the leader produces a new leader within 3 s (median over 20 E2E runs) and no
   acknowledged `ProposeAsync` is lost.
3. A 4th and 5th node started at any time become voters automatically; a gracefully stopped node
   is removed within `LeaveTimeout`; a killed node is demoted/removed after `StaleNodeTimeout`,
   respecting `MinVoters`.
4. Two clusters with different names on the same vhost never interfere (E2E test).
5. Deterministic simulation passes 10,000 random seeds with all invariants holding, and every
   bug found was turned into a fixed-seed regression test.
6. Throughput baseline is measured and published in docs (proposals/s and p99 commit latency, 3
   nodes, local RabbitMQ). No hard target for V1.
7. `RaftMq.Core` and `RaftMq.Transport.RabbitMQ` are published to nuget.org as a 0.x release with README, symbols
   and SourceLink; the getting-started doc works copy-paste.
8. The sample dashboard can spawn, kill, pause and stop nodes and shows the resulting elections
   and membership changes live.
9. CI runs build, format check, unit and integration tests on Linux and Windows for every PR.

## Out of Scope (Deferred)

- **Kafka plugin** — per-node inboxes map poorly onto Kafka (topic per node, or one shared topic
  where every node reads everything); needs its own design note. The transport contract is
  reviewed against Kafka now so it will not need to change (D-2).
- **Other brokers** (Azure Service Bus, NATS, Redis Streams, SQS) — after Kafka proves the plugin
  model.
- **Message signing / encryption at the Raft layer** — broker TLS and ACLs only in V1 (D-6).
  Notes for the V1.1 design (from review issue #123): a forged leader `Heartbeat` can trigger a
  split-bootstrap dissolve and a forged `Leave` can remove a member, because `From` is taken as
  given. An optional shared-key HMAC on the envelope stops outsiders but does not bind `From` to a
  node (any key holder can still forge any member; per-node keys or signatures would). It needs
  replay protection (a timestamp or counter inside the MAC, with a window based on
  `DiscoveryHeartbeatInterval`), key rotation (accept two keys during a rollover) and a protocol
  version bump. Cheap hardening worth considering on its own: accept a split-bootstrap heartbeat
  only from a sender heard announcing for at least a heartbeat interval, and accept `Leave` only
  from a member of the current configuration.
- **Lease-based reads** — need clock-drift assumptions; ReadIndex only.
- **Joint consensus / multi-server changes at once** — single-server changes cover auto-discovery.
- **Persistent storage beyond files** (SQLite, RocksDB, cloud blobs).
- **Multi-Raft / sharding** (many Raft groups per process).
- **Higher-level primitives** (distributed lock, leader-only `BackgroundService`) — natural next
  layer on top of `IStateMachine`. A message queue for applications is not planned at all (D-7).
- **Running E2E in CI** — local only for V1, as requested.
- **Docker-container-per-node sample mode** (D-9).
- **Broker-lock bootstrap** (a node that wins an exclusive RabbitMQ queue starts the cluster alone)
  — zero-config, but the owner preferred the explicit expected node count (D-3), and it would add
  an optional capability to `ITransport`.
- **Rolling upgrades across versions** — all nodes must run the same minor version in V1 (D-10).

## Decisions

Answered by the owner on 2026-12-09.

- **D-1 Target frameworks:** library packages multi-target `net10.0;net11.0`; drop `net10.0` when
  .NET 12 LTS ships.
- **D-2 Kafka:** not in V1. RabbitMQ only; Kafka plugin in V1.1 with its own design note.
- **D-3 Bootstrap:** default `ExpectInitialMembers(3)`: the cluster forms once the expected
  number of nodes has announced. Broker-lock bootstrap is deferred.
- **D-4 RabbitMQ in CI:** the RabbitMQ plugin's conformance tests run in CI on the Linux leg only,
  against a RabbitMQ service container (free on this public repo). The CI change ships together
  with the first plugin test project: `RaftMq.Transport.RabbitMQ.Tests` is left out of
  `RaftMq.CI.slnf` and gets its own Linux-only CI step, and CONTRIBUTING.md is updated, since it
  currently says Docker-based tests never run in CI. Testcontainers E2E stays local.
- **D-5 Serializer:** System.Text.Json with source generation.
- **D-6 Security:** broker-level authentication, TLS and ACLs are enough for V1. No message
  signing at the Raft layer.
- **D-7 Scope of "MQ":** the message queue is only the transport. raft-mq offers no queue to
  applications. The GitHub repo description should say the same.
- **D-8 Package ids:** no owner prefix: `RaftMq.Core`, `RaftMq.Transport.RabbitMQ`, later
  `RaftMq.Transport.<Broker>`. All free on nuget.org as of 2026-12-09.
- **D-9 Sample nodes:** child processes of the dashboard. No Docker-per-node mode.
- **D-10 Protocol versions:** all nodes of a cluster must run the same `major.minor` protocol version in
  V1. A node drops messages from a different version and logs it; no rolling upgrades.
- **D-11 Assertions:** FluentAssertions. Free here because testing an open-source project is
  non-commercial use under its license, and it never ships in the packages.
- **D-12 Package versioning:** automatic in CI via release-please and Conventional Commits (PR #9).
- All other assumptions the first draft marked as guesses were confirmed by the owner on
  2026-12-09 (single RabbitMQ connection per node, shipped `KeyValueStateMachine`, default
  timings, Blazor dashboard, InMemory transport inside the core package, 85 % coverage target
  without a hard gate, no throughput target for V1).

## Open Questions

None. All questions were answered on 2026-12-09; see [Decisions](#decisions).
