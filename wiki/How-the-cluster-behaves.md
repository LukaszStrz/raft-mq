This page follows a three-node cluster through its life, one situation at a time: what the nodes
do, how long it takes, and what your application notices. The timings are raft-mq's defaults and
come from a real run of the [sample dashboard](Try-it-with-the-sample-app-and-dashboard).

New to the words *leader*, *term* or *majority*? Read
[Raft in plain language](Raft-in-plain-language) first, or keep the
[glossary](FAQ-and-glossary#glossary) open.

## 1. The cluster starts

You start three copies of your service with the same cluster name.

1. Each node connects to the broker and starts **announcing itself** about once a second.
2. Each node waits until it has heard **three** starting nodes, itself included (three is the default
   number of founding members).
3. The three agree on the founding group through a short handshake, and the cluster exists: three
   voters, no leader yet.
4. A second or two later, one node's election timer runs out first. It asks for votes, gets them,
   and becomes the leader of **term 1**.

From the first start to a working leader takes a few seconds. It doesn't matter if you start the
nodes at the same moment or minutes apart: the first ones simply wait for the others.

**What your app sees:** until there is a leader, writes and consistent reads fail with
`NotLeaderException` ("no leader yet"). Once the leader is elected, every node raises
`LeaderChanged`.

![The dashboard right after Start cluster: three voters, node-1 leads in term 1](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-cluster-up.png)

## 2. Your app writes something

Your code on any node calls `ProposeAsync` with a command, say "set color to blue".

1. If that node is a follower, it forwards the command to the leader.
2. The leader adds it to its log and sends it to the followers.
3. Once two of the three nodes have stored it, it is **committed**.
4. Every node applies it to its state, and your call returns the result.

This takes a few broker round trips, typically milliseconds. To read the latest value from any node,
call `ReadBarrierAsync` first; it makes sure this node has caught up with everything committed so
far. Without it, a read is faster but may be slightly behind.

## 3. A new node joins

You start a fourth copy while the cluster runs.

1. The newcomer announces itself. It hears that the cluster already exists, so it doesn't try to
   found a new one. If the cluster is busy choosing a new leader at that moment (say the old one
   just crashed), the newcomer simply waits for the new leader, even when several newcomers start
   together.
2. The leader adds it as a **learner**: it receives the whole history (or a snapshot of it) but
   doesn't vote yet.
3. Once it has caught up and answered the leader promptly for a couple of seconds, the leader
   promotes it to **voter**.

In the test run, the new node was a learner one second after it started and a voter three seconds
after that. Your app on the new node can read the replicated state as soon as it has caught up.

## 4. The leader crashes

The leader's process dies without warning: a crash, a `kill -9`, a power cut.

1. The followers stop receiving heartbeats.
2. After a random wait of 1 to 2 seconds, one follower asks for votes for **term 2**.
3. The other surviving follower votes for it. Two of three is a majority, so it becomes the new
   leader.

In the test run, the new leader was in place **two seconds** after the crash. Nothing that was
committed is lost: a node can only win the election if its log holds every committed entry.

**What your app sees:**

- For those one or two seconds, writes fail with `NotLeaderException`. Retry after a short pause.
- A write that was in flight when the leader died may fail with `ProposalOutcomeUnknownException`:
  it may or may not have been applied. Retry it **with the same proposal id** that the exception
  gives you, and raft-mq makes sure it is applied at most once. The
  [Getting started](https://github.com/LukaszStrz/raft-mq/blob/main/docs/getting-started.md#handle-an-unknown-outcome)
  guide has a retry loop to copy.
- Every node raises `LeaderChanged` with the new leader and term.

![After killing the leader: node-1 is gone, node-3 leads in term 2, and both survivors still have color = blue](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-leader-killed.png)

## 5. The crashed node is replaced

The dead node is still listed as a voter. raft-mq doesn't remove it right away, because a node that
is only briefly gone (a restart, a long pause) should be able to come back.

- If a voter stays silent for **30 seconds**, the leader **demotes** it to learner. If it stays
  silent for another 30 seconds, the leader **removes** it for good.
- There's a safety floor: the cluster never shrinks below **3 voters** this way. If you have only
  three voters and one dies, the dead one keeps its vote until a replacement has joined and been
  promoted. Meanwhile the cluster still works, with two of three, and the leader reports itself as
  *degraded*.

In the test run, a fourth node was started right after the crash. It became a voter within seconds;
the dead node was demoted 30 seconds after the crash and removed 30 seconds after that.

Why the floor? Imagine the broker connection failing for the nodes one by one. Without a floor, the
cluster could shrink step by step to a single node that believes it is the majority on its own.
With the floor, a cluster that loses too many nodes **waits** instead, and continues when they come
back.

![The membership timeline shows node-4 joining and being promoted, then node-1 being demoted and removed](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-node-replaced.png)

## 6. The leader is cut off, then comes back

The leader keeps running, but loses its network: it can't reach the broker for a while.

1. The others stop hearing it and elect a new leader in a new term (**term 3** in the test run, two
   seconds later).
2. The cut-off node notices it can no longer reach a majority, and steps down by itself. It can't
   accept writes anymore. It keeps checking, politely, whether it could win an election (the
   dashboard shows it as `PreCandidate`), but it can't, because it's alone.
3. When the network returns, it hears the new term, becomes a follower, and catches up on what it
   missed.

The important part: at no point could two leaders both **commit** writes. The old leader can't
reach a majority, so nothing it does on its own counts.

![The old leader node-3 is cut off: shown as stale and PreCandidate, while node-2 leads in term 3](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-leader-paused.png)

## 7. A node leaves on purpose

You shut a node down gracefully (Ctrl+C, a deployment scaling down, or `LeaveAsync` in your code).

1. The node announces that it is leaving.
2. If it is the leader, it first **hands over** leadership to the most up-to-date follower, so the
   cluster doesn't have to wait for an election timeout.
3. The leader removes the node from the voters through the log.
4. The node wipes its local state and stops.

In the test run, stopping the leader moved leadership to another node within the same second, with
no gap in service. A node that left is gone for good: if you start it again, it joins as a brand-new
member with a new id.

![Stopping the leader: node-2 leaves, and node-4 takes over in term 4 within the same second](https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/wiki/images/dashboard-leader-stopped.png)

Leaving shrinks the cluster, which is what you want when you scale down. For a quick restart of a
node that keeps its data on disk, raft-mq doesn't leave by default, so the node comes back as the same
member. See [Leaving versus restarting](https://github.com/LukaszStrz/raft-mq/blob/main/docs/membership.md#leaving-versus-restarting).

## 8. Too many nodes are down

If more than half of the voters are down or cut off, the remaining nodes can't form a majority.
They can't elect a leader, and they can't commit writes. Writes fail with `NotLeaderException`, and
the health check reports the nodes as degraded.

This is Raft's deliberate choice: **wait rather than risk disagreement**. As soon as enough nodes
return, they elect a leader and carry on, with everything that was committed before still there.

## Summary

| Situation | Leader available again after | What your app sees |
| --- | --- | --- |
| First start | a few seconds after the last founding node starts | `NotLeaderException` until then |
| Node joins | no interruption | nothing; the new node catches up |
| Leader crashes | about 1 to 2 seconds | `NotLeaderException` or `ProposalOutcomeUnknownException` briefly |
| Leader cut off | about 1 to 2 seconds | same as a crash |
| Node leaves gracefully | no interruption (leadership is handed over) | nothing |
| Majority lost | when a majority returns | `NotLeaderException`, degraded health |

## Where next?

- See it yourself: [Try it with the sample app and dashboard](Try-it-with-the-sample-app-and-dashboard).
- The details: [Membership](https://github.com/LukaszStrz/raft-mq/blob/main/docs/membership.md)
  (bootstrap, joins, stale members, the voter floor) and
  [Concepts](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md#proposals) (proposals,
  errors and reads).
