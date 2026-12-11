Welcome to the raft-mq wiki. These pages explain raft-mq in plain language, for readers who have
never met Raft before. When you want the exact details, each page links to the
[reference documentation](https://github.com/LukaszStrz/raft-mq/tree/main/docs) in the repository.

## What is raft-mq?

Imagine you run three copies of the same service, for resilience. Sooner or later they need to
agree on something: which copy runs the nightly job, what the current price list is, who holds a
lock. If each copy keeps its own notes, the notes drift apart, and the copies start to disagree.

raft-mq is a .NET library that keeps those copies in agreement. It gives them:

- **One leader at a time.** The copies pick one of themselves to be in charge, and pick a new one
  automatically when the leader disappears.
- **One shared record.** Every change goes through the leader into a shared, numbered list of
  changes. Every copy applies that list in the same order, so every copy ends up with the same
  state, even when some of them crash or lose the network for a while.

The way the copies agree is a well-known method called **Raft**. You don't need to know it to use
raft-mq, but [Raft in plain language](Raft-in-plain-language) explains it in ten minutes.

What makes raft-mq different from other Raft libraries is how the copies talk: not directly to each
other, but through a **message broker** such as RabbitMQ, which many teams already run. Copies don't
need each other's addresses; they only need the broker and a shared cluster name. They find each
other on their own. [Why a message queue?](Why-a-message-queue) tells you more.

## Where to start

| Page | Read it to |
| --- | --- |
| [Raft in plain language](Raft-in-plain-language) | Understand leaders, votes, terms and the shared log, with everyday comparisons. |
| [Why a message queue?](Why-a-message-queue) | See what it means that the broker is the only network, and how nodes find each other. |
| [How the cluster behaves](How-the-cluster-behaves) | Follow a cluster through its life: starting, a node joining, the leader crashing, a node leaving. |
| [Try it with the sample app and dashboard](Try-it-with-the-sample-app-and-dashboard) | Start a cluster on your machine and break it on purpose, with a dashboard that shows what happens. |
| [FAQ and glossary](FAQ-and-glossary) | Find short answers to common questions, and every Raft word used on these pages. |

If you'd rather write code first, the repository's
[Getting started](https://github.com/LukaszStrz/raft-mq/blob/main/docs/getting-started.md) guide
builds a small three-node key-value store in about ten minutes.

## Good to know

- raft-mq is young: it has not reached 1.0, and its public API can still change between `0.x`
  releases.
- It runs on .NET 10 and .NET 11, and is tested on Windows and Linux.
- RabbitMQ is the first supported broker. Other brokers can be added as plugins; see
  [Writing a transport plugin](https://github.com/LukaszStrz/raft-mq/blob/main/docs/plugin-authoring.md).
- Found something unclear or wrong on these pages?
  [Open an issue](https://github.com/LukaszStrz/raft-mq/issues/new/choose).
