# raft-mq documentation

raft-mq runs the Raft consensus algorithm over a message broker. Instances of a service that share
a broker and a cluster name find each other, elect a leader and keep a replicated state machine in
step, without a list of peers and without connections between them.

> raft-mq is under active development and has not reached 1.0. Public APIs can still change between
> `0.x` releases.

| Guide | Read it to |
| --- | --- |
| [Getting started](getting-started.md) | Run a three-node cluster over RabbitMQ and propose and read your first commands. |
| [Concepts](concepts.md) | Understand how raft-mq uses the broker, what Raft guarantees, and what your state machine must do. |
| [Configuration](configuration.md) | Look up every option of `AddRaftMq`, the RabbitMQ transport and file storage, with defaults and rules. |
| [Membership](membership.md) | Learn how a cluster forms, how nodes join and leave, and what happens to stale and removed nodes. |
| [Observability](observability.md) | Set up logging, metrics, tracing and the health check, and know what to watch. |
| [Writing a transport plugin](plugin-authoring.md) | Connect raft-mq to another broker: the transport contract, packaging and the conformance tests. |
| [Benchmarks](benchmarks.md) | See how fast a three-node cluster over RabbitMQ fails over and commits, and run the benchmarks yourself. |
| [Wire protocol](protocol.md) | Read the messages nodes exchange: the envelope, its JSON encoding, every message type and the exchanges they take part in. |

The design reference is the [V1 specification](../spec/SPEC.md). Where a guide and the
specification disagree, the specification and the XML documentation of the public API are right;
please [open an issue](https://github.com/LukaszStrz/raft-mq/issues/new/choose).
