# Concepts

This page explains how raft-mq works and what it expects from your code. For the full design, see
the [V1 specification](../spec/SPEC.md).

## What raft-mq gives you

raft-mq gives a group of processes **leader election** and a **replicated state machine**: every
node applies the same commands in the same order, so every node ends up with the same state. Use it
for state that must stay consistent across instances of a service, such as configuration, job
ownership, locks or sequence numbers.

The broker is **only the transport**. raft-mq does not offer a message queue to applications, and
your commands are not broker messages you can consume.

## The broker as transport

Most Raft libraries need every node to reach every other node's address. raft-mq nodes never
connect to each other: every Raft message, discovery announcement and heartbeat goes through the
broker. Instances that can reach the broker and share a cluster name form one cluster.

```text
┌───────────────────────────────────────────────────────────┐
│ Your app: IStateMachine, ProposeAsync, LeaderChanged      │
├───────────────────────────────────────────────────────────┤
│ RaftMq.Core: Raft engine, membership, discovery, storage  │
├───────────────────────────────────────────────────────────┤
│ ITransport: implemented by a broker plugin                │
├──────────────────────────────┬────────────────────────────┤
│ InMemory (tests, demos)      │ RabbitMQ                   │
└──────────────────────────────┴────────────────────────────┘
```

Raft is built for an unreliable network, so the engine asks little of the broker. Messages may be
lost, duplicated, delayed or reordered; Raft resends what matters. Messages are not persisted or
acknowledged, and they expire after a short time-to-live, so a node that returns from a pause is
not flooded with stale traffic. The price is latency: each message takes a broker hop, so the
default timeouts are longer than in a direct-TCP Raft (see [Configuration](configuration.md#timing)).

With RabbitMQ, each cluster uses two exchanges and one queue per node, all non-durable:

| Object | Name | Use |
| --- | --- | --- |
| Direct exchange | `raftmq.{cluster}.rpc` | Messages to one node (routing key = node id) |
| Fanout exchange | `raftmq.{cluster}.control` | Discovery and control broadcasts to every node |
| Queue | `raftmq.{cluster}.node.{nodeId}` | The node's inbox: exclusive, auto-delete, with a message TTL |

The inbox is exclusive, so a second process that starts with the id of a live node fails to start.
Two processes must never share a node id: that could make one node vote twice.

## Nodes, roles and terms

Every node has a 128-bit `NodeId`, written as 32 lowercase hex digits. Each node plays one role
(`RaftRole`):

| Role | Meaning |
| --- | --- |
| `Leader` | Accepts proposals, replicates the log and decides what is committed. At most one per term. |
| `Follower` | A voter that follows the leader. |
| `PreCandidate` | A voter that has lost touch with the leader and checks whether it could win an election, without disturbing the cluster. |
| `Candidate` | A voter that started an election in a new term. |
| `Learner` | A member that receives the log but does not vote. New nodes start as learners. |

Time is divided into numbered **terms**. Each election starts a new term, and a term has at most
one leader. A leader that stops hearing from a majority of voters steps down by itself
(CheckQuorum).

The **voters** of the cluster configuration (`IRaftNode.Configuration`) decide everything: an entry
is committed once a majority of voters has stored it, and a leader needs a majority to be elected.
With 3 voters the cluster survives 1 failure; with 5 voters, 2.

## Proposals

`IRaftNode.ProposeAsync(command)` sends a command through the cluster:

1. The leader appends the command to its log and replicates it to the other members.
2. Once a majority of voters has stored it durably, the entry is **committed** and never lost.
3. Every node applies committed entries to its state machine, in log order.
4. The call returns what `IStateMachine.ApplyAsync` returned for the command.

On a follower, the command is forwarded to the leader and the call returns the leader's result;
the follower may not have applied the command itself yet. Turn forwarding off with
`ProposalForwarding = false` to get a `NotLeaderException` naming the leader instead.

`ProposeAsync` fails with:

| Exception | Meaning |
| --- | --- |
| `NotLeaderException` | No leader is known, or forwarding is off. The command was not proposed. `LeaderId` names the leader when it is known. |
| `ProposalOutcomeUnknownException` | The call was cancelled, the leader changed, or a forward got no answer: the command may or may not be applied. Retry with its `ProposalId` (see below). |
| `RemoteApplyException` | The command was forwarded and the leader's `ApplyAsync` threw. `ExceptionType` and `Message` describe the exception. |
| `ArgumentException` | The command is larger than `MaxBatchBytes`. |
| Your exception | On the leader, whatever `ApplyAsync` threw for the command. |

### Exactly-once retries

A command whose outcome is unknown can be retried safely. Every proposal carries an id
(`ProposalId`: the node's client id and a sequence number), and the replicated state remembers the
results of recent proposals. Retry with `ProposeAsync(command, proposalId, cancellationToken)`,
using the id from the `ProposalOutcomeUnknownException`: if an earlier attempt was applied, you get
its result and the command is not applied again.

A retry is safe within `ProposalRetryWindow` (1 minute by default) after the last attempt ended,
and only on the node that issued the id, in the same run of the process. After that, the proposal
is *settled*: a late copy of it is skipped rather than applied, and a retry throws
`ProposalOutcomeUnknownException` with a `null` `ProposalId`. See
[Getting started](getting-started.md#handle-an-unknown-outcome) for a retry loop.

## Reads

The state machine is your own object, so reading it is up to you. raft-mq gives two kinds of read:

- **Local read.** Read the state machine directly. It is fast but may be stale: a follower can lag
  behind the leader, and a node cut off from the cluster keeps its old state.
- **Linearizable read.** Call `await node.ReadBarrierAsync()` first. It returns once this node has
  applied every command committed before the call, so the read that follows sees them. It works on
  the leader, followers and learners; it costs a round of heartbeats to a majority, and from a
  follower a message to the leader. It throws `NotLeaderException` when no leader can confirm the
  read; try again later.

## The state machine

You implement `IStateMachine` (or use the ready-made `KeyValueStateMachine`):

| Method | Called |
| --- | --- |
| `ApplyAsync(entry, ct)` | For every committed command, in log order, on every node. `entry.Payload` is the command, and `entry.Timestamp` the leader's time when it appended it. Returns the result for the proposer. |
| `CreateSnapshotAsync(stream, ct)` | When enough entries were applied since the last snapshot. Write the whole state. |
| `RestoreSnapshotAsync(stream, ct)` | On start, if storage holds a snapshot, and when a node that is too far behind receives the leader's snapshot. Replace the whole state. |

The engine calls these methods one at a time, never concurrently, on its own applier loop. A slow
apply never delays elections or heartbeats; it only delays later results. Reads from other threads
can run at the same time as an apply, so publish the state safely (for example with immutable
collections and `Volatile.Write`, as `KeyValueStateMachine` does).

Rules:

- **Deterministic.** Given the same state and entry, every node must reach the same state and
  return the same result. Don't read the clock (use `entry.Timestamp`), random numbers, files or
  other services inside `ApplyAsync`.
- **Finish or have no effect.** An exception thrown by `ApplyAsync` is the command's outcome: the
  proposer's `ProposeAsync` throws it and the entry counts as applied. It must leave the state
  unchanged and be thrown on every node alike, such as a `FormatException` for a malformed
  command. The cancellation token fires only when the node stops; an apply cancelled that way runs
  again on the next start.
- **Snapshots.** `CreateSnapshotAsync` must write everything `RestoreSnapshotAsync` needs to rebuild
  the state, possibly on another node. V1 holds a snapshot in memory while it is taken and sent, so
  it must fit in memory and stay below 2 GiB.

The engine takes a snapshot after `SnapshotThresholdEntries` entries (10,000) or
`SnapshotThresholdBytes` payload bytes (64 MiB) since the last one, then drops the log entries the
snapshot covers.

A leader that is sending its snapshot to a node that joins, or that was away too long, puts the next
snapshot off until that node has been sent the committed entries after it too. Otherwise the node
would have to start over with each new snapshot, and might never catch up while the cluster is busy.
The leader's log is longer than usual meanwhile, within limits: it takes the next snapshot anyway once
the node makes no progress for 10 seconds, or once the payload bytes since the last snapshot, plus 192
bytes for each entry past `SnapshotThresholdEntries`, reach `SnapshotThresholdBytes` plus the size of
that snapshot.

## Storage

Each node persists its current term, its vote, its log and its latest snapshot. Raft's safety
depends on them surviving a restart.

| Storage | Use with |
| --- | --- |
| `InMemoryStorage` (the default) | Tests, demos, and nodes that can rejoin as new nodes. Leave `NodeId` unset so the node gets a **new id on every start**: a node that restarts under the same id with its memory wiped can vote twice in one term or lose entries it acknowledged. |
| `FileStorage` (`UseFileStorage(directory)`) | Production nodes that should resume after a restart. The node must come back under the **same id on every start**. The hosted service takes care of that: it keeps the id in a `node-id` file in the directory. With `RaftNodeBuilder`, which does not, pass the same id to `WithNodeId` every time, for example with `NodeId.FromEnvironmentOrNew()` and the `RAFTMQ_NODE_ID` environment variable. One directory belongs to one node. |

`FileStorage` writes append-only segment files with a CRC-32C per record and forces writes to the
disk (`FlushMode.Always`). `FlushMode.MetadataOnly` is faster but can lose acknowledged entries on
a power loss or operating system crash; use it only if you accept that risk.

On Linux and macOS, `FileStorage` creates its directory with mode 0700, so that only the user the
node runs as can read the replicated data in it. A directory that already exists keeps its mode. To
give a group access, for example for a backup tool, create the directory yourself before the node's
first start: `install -d -m 0750 -o <node user> -g <group> <directory>`.

A node that restarts with its stored state resumes as the same member. A node with in-memory
storage, or a new id, joins as a new member, and the leader removes its old identity once it has
been silent for `StaleNodeTimeout` (see [Membership](membership.md)).

## Running without dependency injection

`AddRaftMq` is the usual way to run a node. Console tools and tests can use `RaftNodeBuilder`
instead:

```csharp
using RaftMq;
using RaftMq.Transport.RabbitMQ;

await using var node = await new RaftNodeBuilder("quickstart")
    .UseTransport(new RabbitMqTransport(new RabbitMqTransportOptions()))
    .UseStateMachine(new KeyValueStateMachine())
    .StartAsync();
```

The builder exposes the cluster name, node id, bootstrap mode, transport, storage, state machine,
logger factory, metadata, proposal forwarding and automatic membership. It uses the default timing
and replication settings. Unlike the hosted service, it does not replace a node that was removed:
start a new builder, transport, storage and state machine, with a new id, yourself. Disposing the
node stops it at once without leaving the cluster; call `LeaveAsync` first to leave gracefully.

## Versions

Every node of a cluster must run the same major and minor version of raft-mq. Messages carry the
protocol version, and nodes drop messages of another version, logging once per sender. V1 does not
support rolling upgrades between versions.

## Security

raft-mq relies on the broker for authentication and encryption:

- Use TLS (an `amqps://` connection string) and credentials of your own, not `guest`.
- Run each cluster on a dedicated virtual host, and restrict who can publish to *and* consume from
  its exchanges.
  **Anyone who can publish to a cluster's exchanges can impersonate a node**: messages are not
  signed or authenticated in V1, and a node takes the sender id in a message as given. Broker
  permissions are the only protection. Such a client can:
  - take over as a fake leader, disrupt elections, and inject or overwrite log entries;
  - stop elections for good: a node stores the highest term it hears, so after one message with the
    largest possible term (`long.MaxValue`) it never starts an election again, not even after a
    restart;
  - knowing only the cluster name, make a cluster that has applied no application command
    [dissolve](membership.md#split-bootstrap), so that every node wipes its storage, or make any
    cluster report a [split bootstrap](membership.md#split-bootstrap) for good (a `SplitBootstrap`
    error that only an operator can clear);
  - if it can also read the discovery traffic, [remove](membership.md#leaving-the-cluster) any
    member except the leader for good, by sending `Leave` in its name: the id is tombstoned and the
    node wipes its storage. Graceful leave is not bounded by `MinVoters`, so this can strip a
    cluster down to its leader.
- Some limits bound what a rogue or broken publisher can make a node store or log, but they are not a
  substitute for broker permissions:
  - discovery keeps at most 1,024 nodes, each with an incarnation of at most 64 characters, a library
    version of at most 256 and 64 metadata entries of at most 8,192 characters in total, and ignores
    a message over these limits;
  - a node queues at most 4,096 received messages and drops the rest;
  - a leader records at most 64 other clusters of a split bootstrap;
  - text from a message that a node refuses is shortened, and its control characters replaced,
    before it is logged.
