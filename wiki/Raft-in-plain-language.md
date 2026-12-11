Raft is a recipe that lets a small group of computers behave like one reliable computer, even when
some of them crash. This page explains it with everyday comparisons. There is no math here; if you
want the full rules, the [Raft paper](https://raft.github.io/raft.pdf) and the repository's
[Concepts](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md) page have them.

## The problem: a shared notebook

Picture a small club that keeps one notebook of decisions: "Anna pays the rent", "Meeting moved to
Friday". Everyone wants their own copy of the notebook, and every copy must say the same thing in
the same order. But members sometimes miss a meeting, phone lines drop, and messages arrive late or
twice.

If everyone wrote in their own copy whenever they liked, the copies would soon disagree. Raft's
answer is simple: **pick a secretary, and only the secretary writes.**

In raft-mq, each member of the club is a **node**: one running copy of your service. The club is
the **cluster**.

## The leader: one secretary at a time

At any moment, one node is the **leader** (the secretary). The others are **followers**. All
changes go through the leader:

1. Someone asks for a change, such as "set color to blue". If they ask a follower, the follower
   passes the request to the leader.
2. The leader writes the change at the end of its notebook, with the next number: entry 7.
3. The leader sends entry 7 to every follower, and each follower copies it into its own notebook.
4. As soon as **more than half** of the nodes have entry 7, it is **committed**: it is safe for good,
   and it will never be lost or changed.
5. Every node now applies entry 7 to its own state. The person who asked gets the answer.

The notebook is called the **log**, and each line is a **log entry**. Because everyone applies the
same entries in the same order, everyone ends up with the same state.

```text
   "set color=blue"
         │
         ▼
   ┌──────────┐   entry 7    ┌───────────┐
   │  Leader  │ ───────────► │ Follower  │  ✓ has entry 7
   │ log: 1-7 │              └───────────┘
   └──────────┘   entry 7    ┌───────────┐
         │      ───────────► │ Follower  │  (offline for now)
         │                   └───────────┘
         ▼
   2 of 3 have it: committed. Everyone applies it.
```

## Why "more than half" is the magic number

Raft makes every decision by **majority** (also called a **quorum**): more than half of the voting
nodes. That is what makes it safe:

- Two different majorities of the same group always share at least one member. So two
  conflicting decisions can never both win, because the shared member would have to agree to both.
- The cluster keeps working as long as a majority is alive and can talk. With 3 voters, it survives
  1 failure. With 5 voters, it survives 2.

| Voters | Majority | Failures it survives |
| --- | --- | --- |
| 1 | 1 | 0 |
| 3 | 2 | 1 |
| 5 | 3 | 2 |
| 7 | 4 | 3 |

This is also why clusters usually have an odd number of voters: a fourth voter raises the majority
to 3 without letting the cluster survive any more failures.

## Heartbeats: "I'm still here"

A leader that has nothing new to write still sends a short message to every follower a few times a
second: a **heartbeat**. It is the secretary waving from across the room. As long as followers see
the wave, they know the leader is alive and they stay quiet.

## Elections: choosing a new secretary

If the waving stops, because the leader crashed or got cut off, followers notice. Each follower
waits a random amount of time (in raft-mq, between 1 and 2 seconds by default), and the first one
whose timer runs out says: "I haven't heard from the leader. I'd like to be the leader. Will you vote
for me?" It becomes a **candidate**.

- Each node votes **at most once per election**, for the first suitable candidate that asks.
- A node refuses to vote for a candidate whose notebook is behind its own. So the winner always has
  every committed entry: nothing safe is ever lost in an election.
- A candidate that gets votes from a majority becomes the new leader and starts sending heartbeats.

The random wait matters: it makes it likely that one follower asks first and wins, instead of
everyone asking at once and splitting the vote. If the vote does split, nobody wins, the timers run
again, and a new election starts a moment later.

raft-mq also has a polite pre-check, the **pre-vote**: a follower first asks "would you vote for me
if I asked?" before starting a real election. A node that was merely cut off for a while can't
disrupt a healthy cluster when it comes back.

## Terms: numbered chapters

Every election starts a new **term**, a number that only goes up: term 1, term 2, term 3. Think of it
as a chapter number in the club's history, and each chapter has at most one secretary.

Terms let nodes spot old news. If a leader from term 2 was cut off and comes back, it sees that
others are already in term 3. It knows it has been replaced and quietly becomes a follower. Anything
it wrote in its own notebook that never reached a majority is replaced by what the new leader has.

## Voters and learners

Not every node needs to vote. A brand-new node starts as a **learner**: it receives the log and keeps
up, but it doesn't vote yet. Once it has caught up, the leader promotes it to **voter**. This keeps a
slow newcomer from tipping the majority while it is still copying the history.

## Snapshots: not keeping the notebook forever

A notebook that only grows would eventually fill every disk. So from time to time each node writes
down a summary of its current state, a **snapshot**, and throws away the log entries the snapshot
already covers. A node that has fallen far behind gets the leader's snapshot instead of thousands of
old entries.

## What Raft does not do

- **It is not a database.** Raft keeps your state in agreement; the state itself is whatever you
  build (in raft-mq, your **state machine**). raft-mq comes with a simple key-value store to start.
- **It needs a majority.** If more than half of the voters are down or cut off, the cluster stops
  accepting changes until they return. That is on purpose: it is better to wait than to let two
  halves disagree.
- **It is not fast at scale.** Every change waits for a majority. Raft suits small, important state,
  such as configuration, locks, job ownership or counters, not a firehose of data.

## Where next?

- [Why a message queue?](Why-a-message-queue): how raft-mq nodes talk to each other.
- [How the cluster behaves](How-the-cluster-behaves): what all of this looks like when you run it.
- [FAQ and glossary](FAQ-and-glossary): every term on this page, in one line each.
- The details: [Nodes, roles and terms](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md#nodes-roles-and-terms)
  and [Proposals](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md#proposals) in
  the Concepts guide.
