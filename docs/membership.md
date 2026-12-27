# Membership

raft-mq separates two ideas:

- **Discovery** tells each node which other nodes **exist**. Every node announces itself on the
  cluster's control channel every `DiscoveryHeartbeatInterval` (1 s), with its id, version, start
  time and `Metadata`. `IRaftNode.DiscoveredNodes` lists the nodes a node has heard, members or not.
- **Membership** is the Raft configuration (`IRaftNode.Configuration`), which decides who
  **votes**. It holds the `Voters`, the `Learners` and the `Tombstones` (ids removed for good).

Discovery never changes votes directly. It only informs the leader, which changes the membership
through the Raft log, one node at a time. That keeps automatic membership from breaking Raft's
safety.

## A node's life

```text
start ─► Discovering ─┬─ bootstrap (one of the first n nodes) ──────────► Voter
                      └─ join (the cluster already exists) ─► Learner ─► promoted ─► Voter

Voter ── silent for StaleNodeTimeout ─► Learner (demoted) ── still silent ─► removed
Voter or Learner ── LeaveAsync or host shutdown ─► removed ─► stopped
removed ─► wipe storage, stop ─► the host starts a new node with a new id ─► Discovering
```

A node that restarts with its stored state (`UseFileStorage`, which keeps the node's id with the
state) skips all of this and resumes as the member it was.

## Bootstrap

A new cluster has no configuration yet, so its first nodes must agree on one. Set the mode with
`RaftMqOptions.Bootstrap`:

| Mode | Use |
| --- | --- |
| `BootstrapMode.ExpectInitialMembers(n)` | The default, with `n` = 3. For production. |
| `BootstrapMode.Single` | Development and tests with exactly one node. It forms a one-node cluster at once and leads it. |

With `ExpectInitialMembers(n)`, a starting node waits until it has heard `n` starting nodes,
itself included. The `n` lowest ids among them form the first configuration, through a two-phase
handshake on the control channel: each node proposes a set, **locks** it once every member of the
set proposes the same one, and **commits** it once every member has locked it. A node locks at most
one set, ever, so two clusters can never form with a node in common, even when messages are lost.

What to expect:

- **Start at least `n` nodes.** Until `n` nodes are running, the cluster does not form, and
  proposals fail with `NotLeaderException`. Nodes may be started minutes apart: a node that has not
  locked a set waits as long as it takes.
- **Extra nodes join.** If more than `n` nodes start together, the others wait for the leader and
  join as learners. A node that hears an existing leader before it locks a set joins that cluster
  instead of bootstrapping.
- **New nodes wait for an existing cluster.** A starting node listens for one and a half
  `DiscoveryHeartbeatInterval`s before it may lock a set, so that it hears every running node once.
  While it hears members of an existing cluster of the same name (any role), it does not lock a set
  either: that cluster may be electing a leader, for example right after its leader crashed, and the
  node joins it as soon as the new leader is heard. It waits at most `BootstrapTimeout` (30 s) from
  the first member it heard; if no leader shows up by then (only stranded members of a cluster that
  lost its majority are left), it bootstraps as usual, and [split bootstrap](#split-bootstrap)
  handling takes over. So starting `n` new nodes right after a leader crash adds them to the cluster
  instead of forming a second one beside it.
- **A lock that does not form in time gives up the identity.** A node that locked a set but has not
  committed it within `BootstrapTimeout` (30 s) wipes its storage and stops; the hosted service
  starts a new node with a new id, which discovers again. Unlocking instead would not be safe,
  since other members may already have committed the set.
- **Use the same `n` everywhere.** Every node of a cluster should run with the same bootstrap mode.

### Split bootstrap

Under heavy message loss, two disjoint groups of nodes (for example nodes 1 to 3 and 4 to 6, never
hearing each other) can each form a cluster of the same name. raft-mq detects this: leaders
broadcast which cluster instance (*incarnation*) they lead, and the instance whose member set sorts
last gives way. Its leader commits a `Dissolve` entry, and if the cluster has applied no
application command yet, every member gives up its identity and the hosted service starts new
nodes that join the other cluster.

If a command was already applied, the cluster cannot dissolve without losing data. It keeps
running, logs a `SplitBootstrap` error, and `RaftNodeStatus.SplitBootstrapIncarnations` lists the
other instance (at most 64 of them). An operator must then merge the two clusters by hand.

A member cut off from its own cluster when the `Dissolve` committed can't learn the outcome once
its peers have wiped. After `StaleNodeTimeout` with no leader of its own, while it hears the other
cluster's leader, it gives up its identity too if it holds no command at all. If it holds one, even
one that was never applied, it can't tell whether its cluster still runs or dissolved without it,
so it keeps its identity and reports the split the same way (`SplitBootstrapIncarnations`, a
`SplitBootstrap` error, health check `Unhealthy`) until it hears its own leader again. If its
cluster is gone, wipe the node so that it joins the other cluster.

Split detection trusts the leader announcements it hears: a client that can publish to the
cluster's discovery exchange can fake one and trigger a dissolve or a permanent split report. Keep
publish rights to trusted nodes; see [Security](concepts.md#security).

## Joining

With automatic membership (`AutoMembership = true`, the default), a running cluster grows by
itself:

1. A new node starts and announces itself.
2. The leader hears it and adds it as a **learner**: it receives the log, or a snapshot if it is far
   behind, but does not vote.
3. Once the learner has caught up (within 100 entries of the commit index) and has answered the
   leader promptly for a full `ElectionTimeoutMax`, the leader **promotes** it to voter.

A learner that is down is never promoted. A new leader promotes the learners it inherits once it
hears them. The leader never adds a node whose id was removed before (tombstoned), or a node that
belongs to another instance of the cluster.

## Leaving the cluster

`IRaftNode.LeaveAsync` removes a node gracefully, so the remaining voters keep their majority:

1. The node broadcasts `Leave`, and repeats it with every discovery heartbeat until it is removed.
2. If it is the leader, it first hands leadership to the most up-to-date voter, so the cluster
   keeps serving without waiting for an election timeout. It skips voters it heard leave, and a
   leaving voter refuses to take over, so nodes that leave together do not pass leadership back
   and forth; if the handover fails, the leader removes itself.
3. The leader removes the node through the log and tombstones its id.
4. Once the removal commits, the node wipes its storage and stops. `LeaveAsync` completes.

The hosted service calls `LeaveAsync` when the host stops if `LeaveOnShutdown` says so. By
default it does for in-memory storage and does not for durable storage such as `UseFileStorage`;
see [Leaving versus restarting](#leaving-versus-restarting).

Failures:

- If the cluster does not remove the node within `LeaveTimeout` (10 s), for example because no
  leader is reachable, `LeaveAsync` throws `TimeoutException`. The node stays a member and keeps
  running; call it again, or stop the node. On shutdown, the host logs a warning and stops the
  node as a member.
- The only voter of a cluster cannot leave: `LeaveAsync` throws `InvalidOperationException`. The
  host knows this and does not try on shutdown, so a lone `BootstrapMode.Single` node just stops.
- A node that has not joined a cluster yet just wipes its storage and stops.

A node that left is gone for good: its id is tombstoned and never returns. After you call
`LeaveAsync` through the hosted `IRaftNode`, the host does not start a replacement.

The leader takes a `Leave` message's sender id as given, so a client that can publish to the
cluster's exchanges and knows a member's id can remove that member this way. Keep publish rights to
trusted nodes; see [Security](concepts.md#security).

### Leaving versus restarting

Leaving shrinks the cluster, which is right when you scale down. For a restart, such as a
deployment, choose by storage:

- **In-memory storage.** The node comes back with a new id either way, so it leaves on shutdown
  (the default). The cluster replaces the old member with the new one cleanly.
- **File storage.** The node stops as a member (the default) and resumes with its id and log on
  the next start, without a snapshot transfer. A restart that takes longer than `StaleNodeTimeout`
  (30 s) gets the node demoted to learner meanwhile (see [Stale members](#stale-members)); it is
  promoted again once it is back. When you retire the node for good, call `LeaveAsync` yourself or
  set `LeaveOnShutdown = true` for that last run, or let the leader remove it as a stale member.

If the cluster removes a node on file storage while it runs, the host starts a new node with a
new id on the same directory and stores that id before it starts, so the next process resumes as
the new node and not as the removed one.

## Stale members

A node that crashes, or is cut off from the broker, cannot leave. With automatic membership, the
leader tracks when it last heard each member (discovery heartbeats and Raft answers):

- A **voter** silent for `StaleNodeTimeout` (30 s) is **demoted** to learner. If it comes back, it
  catches up from the log and is promoted again.
- A **learner** silent for another `StaleNodeTimeout` is **removed** and tombstoned.

The leader changes one node at a time, lowest id first, voters before learners. A new leader starts
every member's clock at its own election, so each member gets a full timeout after a leader change.
In manual mode the leader never demotes or removes anyone on its own.

Raise `StaleNodeTimeout` if your nodes pause for long (for example long garbage collections or
host suspensions); it must stay at least twice `ElectionTimeoutMax` and `DiscoveryHeartbeatInterval`.

### The minimum voter floor

Stale removal never takes the cluster below `MinVoters` voters (3 by default, or the bootstrap size
if that is smaller: `n` for `ExpectInitialMembers(n)`, 1 for `Single`). Below the floor, a stale
voter stays a voter, and the leader reports itself degraded: `RaftNodeStatus.IsDegraded` is `true`
on the leader.

The floor exists for slow broker outages. Without it, nodes losing the broker one by one could
shrink the cluster to a single voter that believes it alone is the majority. With it, a cluster that
loses its majority stops making progress instead, and resumes when the nodes return.

The floor applies only to stale removal. A graceful `LeaveAsync` can take the cluster below
`MinVoters`, down to one voter.

Every change still needs a majority of the current voters: a leader cut off with a minority cannot
remove anyone, and steps down.

## Removed nodes

A removed node (one that left, was removed as stale, or was removed with `RemoveMemberAsync`) is
told so once its removal commits. It then:

1. stops voting,
2. wipes its storage (term, vote, log, snapshot and configuration),
3. stops. Its calls throw `InvalidOperationException` saying it was removed.

Its id is tombstoned in the replicated configuration, so the cluster never takes it back, and nodes
answer any later message from it with another "you were removed".

The hosted service then starts a **new** node with a **new** id, a new transport, the same storage
location (now empty) and a new state machine instance. The new node joins like any new node and
rebuilds its state from the cluster's log and snapshots. The host does the same when a node's
bootstrap timed out or its cluster dissolved. While this happens:

- `IRaftNode` from the container always talks to the current node, and raises the events of every
  node the host runs. `Id` changes.
- `IStateMachineAccessor<T>.Current` returns the new state machine. The old one is disposed: don't
  keep references to it.
- Proposals and reads fail until the new node has joined and knows the leader.

The host does not replace a node that stopped after a failure (such as a failed storage write), or
one the application told to leave. Its calls fail until the application restarts.

With `RaftNodeBuilder`, nothing is replaced automatically: start a new node with a new id yourself.

## Manual membership

Set `AutoMembership = false` to decide membership yourself. Discovery still fills
`DiscoveredNodes`, but the leader neither adds, promotes, demotes nor removes anyone on its own.
Call these on the leader:

```csharp
await node.AddMemberAsync(newNodeId);     // adds as a learner, completes once it is a voter
await node.RemoveMemberAsync(oldNodeId);  // completes once the configuration without it commits
```

Both are idempotent, so they are safe to call again after any failure. They also work with
automatic membership on. They throw:

| Exception | Meaning |
| --- | --- |
| `NotLeaderException` | This node is not the leader, or stopped leading before the change committed (it may or may not take effect). Call again on the leader. |
| `MembershipChangeInProgressException` | The leader is committing another membership change, the first entry of its term, or a leadership transfer. Call again shortly. |
| `InvalidOperationException` | `AddMemberAsync`: the node was removed before. `RemoveMemberAsync`: the node is the only voter. |

`AddMemberAsync` needs the node to be running and reachable through the broker, or it never
catches up and the call never completes; pass a cancellation token.

## Watching membership

- `IRaftNode.MembershipChanged` is raised on every node when its configuration changes. A
  configuration takes effect as soon as a node appends it, before it commits, so the event can be
  raised again if a new leader replaces the entry.
- `IRaftNode.Configuration` holds the current `Voters`, `Learners` and `Tombstones`.
- `IRaftNode.DiscoveredNodes` lists every node heard on the control channel, with its metadata,
  version and `LastSeen`. A node stays in the list after it goes silent, so check `LastSeen`.
- `IRaftNode.GetStatus()` returns a `RaftNodeStatus` with the role, term, leader, log indexes,
  `IsDegraded` and `SplitBootstrapIncarnations`.
