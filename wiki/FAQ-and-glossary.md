## FAQ

### What is raft-mq for?

For keeping a small amount of important state in agreement across several copies of a service:
configuration, locks, "who runs this job", counters, sequence numbers. Every copy sees the same
changes in the same order, and the state survives the loss of a minority of the copies.

### Is it a message queue, or a database?

Neither. raft-mq **uses** a message queue (such as RabbitMQ) as the network between its nodes, but
it doesn't offer queue features to your app. It also doesn't store your data in tables: you
describe your state in a small class, the **state machine**, and raft-mq keeps every copy of it in
step. A ready-made key-value store is included.

### How many nodes should I run?

Three voters is the usual start: the cluster survives one node failing. Five voters survive two
failures. Prefer odd numbers: a fourth voter doesn't let the cluster survive more failures than three.
Extra nodes are fine too; they simply add to the majority that every change waits for.

### What happens if the leader crashes?

The others notice within a second or two and elect a new leader. Nothing that was committed is
lost. Your app may see a short burst of "no leader" errors; retrying after a moment works. See
[How the cluster behaves](How-the-cluster-behaves#4-the-leader-crashes).

### What happens if the broker goes down?

All nodes lose their network at the same time, so no majority can talk, and the cluster pauses: no
leader, no writes. Nothing committed is lost. When the broker returns, the nodes find each other
again and elect a leader. raft-mq makes sure a broker outage can't shrink the cluster to a lone node
that believes it's in charge.

### Do I need to list my nodes' addresses anywhere?

No. Nodes only need the broker's connection string and a shared cluster name. They announce
themselves on the broker and find each other. See [Why a message queue?](Why-a-message-queue).

### Can two different clusters share one broker?

Yes, as long as they use different cluster names. Nodes with different names never see each other.
For security, it's better to give each cluster its own RabbitMQ virtual host.

### Can I read from any node?

Yes. A plain read on any node is fast but may be slightly behind the leader. If you need the latest
value, call `ReadBarrierAsync` first: it waits until this node has caught up with everything
committed so far.

### Can I write through any node?

Yes. A follower forwards your write to the leader and returns the leader's answer.

### What does my state machine have to do?

Apply each command the same way on every node. In practice: don't use the clock, random numbers or
outside services when applying a command (raft-mq gives you the leader's timestamp if you need a
time), and leave the state unchanged if a command fails. It also needs to save and restore a
snapshot of itself. See
[The state machine](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md#the-state-machine).

### Does a restarted node keep its data?

Only with file storage (`UseFileStorage`). With the default in-memory storage, a restarted node
starts empty, under a new identity, and joins as a new member; the cluster cleans up the old one
after a while. Use file storage in production. See
[Storage](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md#storage).

### How do I run a job on only one instance?

Run it on the leader: check `IsLeader`, or react to the `RoleChanged` event. See
[Run work on the leader only](https://github.com/LukaszStrz/raft-mq/blob/main/docs/getting-started.md#run-work-on-the-leader-only).

### How fast is it?

Every write waits for the leader and a majority to store it, with a hop through the broker each way.
Expect milliseconds per write, not microseconds. Raft suits state that changes a few times a second
to a few hundred times, not high-volume data.

### Is it secure?

raft-mq relies on the broker for security. Use TLS and real credentials, and don't let untrusted
clients publish to the cluster's exchanges: in this version, anyone who can publish there can
pretend to be a node, and could make nodes wipe their data or leave the cluster. See [Security](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md#security).

### Which brokers are supported?

RabbitMQ today. Each broker is a separate plugin package, so others (such as Kafka) can be added. See
[Writing a transport plugin](https://github.com/LukaszStrz/raft-mq/blob/main/docs/plugin-authoring.md).

### Can nodes run different versions of raft-mq?

Not in this version. All nodes of a cluster must run the same major and minor version; upgrade a
cluster by starting it fresh on the new version.

## Glossary

**Applied.** A committed entry that a node has also carried out on its own state machine.

**Bootstrap.** The very first start of a cluster, when the founding nodes agree on who the first
members are. By default, the cluster waits for three founding nodes.

**Candidate.** A node asking the others to vote for it as the new leader.

**Cluster.** The group of nodes that keep one shared log. In raft-mq, nodes on the same broker with
the same cluster name.

**Commit, committed.** An entry is committed once a majority of voters has stored it. A committed
entry is never lost or changed.

**Degraded.** A node or cluster that works but needs attention, for example a leader still counting
a dead voter, or a node that knows no leader.

**Discovery.** How nodes find each other: each one announces itself on the broker about once a
second. Discovery tells who exists, not who votes.

**Election.** How the cluster picks a new leader: a candidate asks for votes, and a majority makes
it leader.

**Election timeout.** How long a follower waits without hearing the leader before it starts an
election. It is random, between 1 and 2 seconds by default, so that one node usually goes first.

**Follower.** A voter that is not the leader. It copies the leader's log and votes in elections.

**Heartbeat.** A short "I'm still here" message. The leader sends Raft heartbeats to its followers
several times a second; every node also sends discovery heartbeats to everyone.

**Leader.** The one node, per term, that accepts changes and decides what is committed.

**Learner.** A member that copies the log but doesn't vote. New nodes start as learners and are
promoted to voters once they have caught up.

**Log, log entry.** The numbered list of changes every node keeps. Each change is one entry.

**Majority, quorum.** More than half of the voters. Every decision in Raft needs one.

**Membership, configuration.** The list of who is in the cluster: the voters and the learners.

**Node.** One running copy of your service, taking part in the cluster.

**PreCandidate.** A node that has lost touch with the leader and checks whether it could win an
election before starting a real one, so it doesn't disturb a healthy cluster. This check is also
called *pre-vote*.

**Proposal.** A change your app asks the cluster to make, with `ProposeAsync`.

**Snapshot.** A summary of a node's state at one point in the log. It lets the node throw away
older entries, and lets a node that's far behind catch up in one step.

**Stale.** A member that has gone silent. The leader demotes a stale voter after 30 seconds, and
removes it 30 seconds later.

**State machine.** Your code that holds the replicated state and applies each committed command to
it, identically on every node.

**Term.** A numbered period of the cluster's history, starting with an election. Each term has at
most one leader. Terms only go up.

**Tombstone.** The record of a node that was removed for good. The cluster never takes that node id
back.

**Transport.** How nodes exchange messages. In raft-mq, a plugin for a message broker, such as
RabbitMQ.

**Voter.** A member that votes in elections and counts towards the majority.

For the exact definitions, see the repository's
[Concepts](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md) and
[Membership](https://github.com/LukaszStrz/raft-mq/blob/main/docs/membership.md) guides.
