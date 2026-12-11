Most Raft libraries need every node to know every other node's address and to open a connection to
each of them. raft-mq takes another road: nodes never talk to each other directly. **Every message
goes through a message broker**, such as RabbitMQ.

## The broker as a post office

Think of the broker as a post office that every node can reach. A node doesn't need to know where
the others live; it drops a letter addressed to "node 4b28..." or "everyone in cluster demo", and
the post office delivers it.

```text
  node-1          node-2          node-3
    │  ▲            │  ▲            │  ▲
    ▼  │            ▼  │            ▼  │
 ┌──────────────────────────────────────────┐
 │        Message broker (RabbitMQ)         │
 │  "to one node" exchange · "to everyone"  │
 │  exchange · one inbox queue per node     │
 └──────────────────────────────────────────┘
```

That brings a few nice things:

- **No peer list to maintain.** You don't configure addresses, ports or service discovery for the
  nodes. Any copy of your service that reaches the broker and uses the same cluster name joins the
  same cluster.
- **Fewer network rules.** Nodes need one outgoing connection, to the broker. They don't accept
  connections from each other, which helps in containers, behind NAT, or in locked-down networks.
- **Use what you already run.** Many teams already operate RabbitMQ. raft-mq reuses it instead of
  asking for another piece of infrastructure.

The price is a little speed: every message takes one extra hop through the broker. That is why
raft-mq's timeouts are a bit longer than those of a Raft that talks over direct connections. For
the kind of state Raft is good for (small and important), this rarely matters.

raft-mq uses the broker **only as a transport**. Your commands are not queue messages that other
apps can read; they live in the Raft log.

## The broker is allowed to be imperfect

You might expect a consensus library to need a very reliable broker, with persistent messages and
acknowledgements. It doesn't. Raft was designed for unreliable networks, so raft-mq accepts that
messages can be **lost, duplicated, delayed or arrive out of order**. Raft simply resends what
matters.

raft-mq even prefers it this way. Its messages are not stored on disk by the broker, and they expire
after a short time. A node that wakes up after a long pause is not flooded with a pile of stale
messages from a minute ago; it simply hears what is happening now.

What the broker can't do is replace the majority rule: if more than half of the voters can't reach
the broker, the cluster waits until they can.

## Finding each other: discovery

How do nodes know who else exists, if nobody has a list? They **announce themselves**. About once a
second, every node broadcasts a short "hello" on the cluster's shared channel: its id, its version
and when it started. These are the **discovery heartbeats**. Every node hears every other node's
hello, so each one keeps an up-to-date picture of who is around.

Discovery only says who **exists**. Who gets a **vote** is a separate, careful decision, made by the
leader through the Raft log itself, one node at a time:

- The leader hears a newcomer's hello and adds it to the cluster as a **learner**.
- Once the learner has caught up with the log, the leader promotes it to **voter**.
- If a member goes silent for a long time (30 seconds by default), the leader demotes it, and later
  removes it.

Keeping "who exists" and "who votes" apart is what lets raft-mq grow and shrink a cluster on its own
without ever breaking Raft's safety rules.

## Starting from nothing: bootstrap

There's one chicken-and-egg moment: the very first start, when there is no leader yet to add anyone.
For this, raft-mq has **bootstrap**. You tell every node how many founding members to expect (3 by
default). Each starting node waits until it has heard that many starting nodes, and then they agree
on the founding group together, through a short handshake on the shared channel. After that, the
cluster elects its first leader and grows as described above.

The handshake is built so that two different clusters can never form with a node in common, even
if messages get lost.

## In RabbitMQ terms

If you open the RabbitMQ management UI while a cluster runs, you'll see, for a cluster named `demo`:

| You'll see | What it's for |
| --- | --- |
| Exchange `raftmq.demo.rpc` | Letters addressed to one node. |
| Exchange `raftmq.demo.control` | Letters to everyone: discovery hellos, bootstrap and leaving. |
| Queue `raftmq.demo.node.<id>` per node | The node's inbox. It disappears when the node stops. |

None of these are durable: they exist only while nodes use them.

## One thing to take seriously: broker permissions

Because the broker is the only network, **anyone who can publish to a cluster's exchanges can
pretend to be a node**. In this version, messages are not signed. So use TLS, use real credentials
(not `guest`), and give each cluster its own virtual host or permissions. The details are in the
[Security](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md#security) section of
the Concepts guide.

## Where next?

- [How the cluster behaves](How-the-cluster-behaves): discovery, joins and elections in action.
- The details: [The broker as transport](https://github.com/LukaszStrz/raft-mq/blob/main/docs/concepts.md#the-broker-as-transport),
  [Membership](https://github.com/LukaszStrz/raft-mq/blob/main/docs/membership.md) and the
  [Wire protocol](https://github.com/LukaszStrz/raft-mq/blob/main/docs/protocol.md).
