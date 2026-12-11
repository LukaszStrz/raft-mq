# raft-mq

A .NET library that implements Raft consensus over a message queue (RabbitMQ, Kafka, ...).
Instances of a service that share a broker and a cluster name find each other, elect a leader and
keep a replicated state machine in step, without a list of peers.

## Documentation

- [Getting started](docs/getting-started.md): run a three-node cluster over RabbitMQ.
- [Concepts](docs/concepts.md): how raft-mq works and what your state machine must do.
- [Configuration](docs/configuration.md): every option, with defaults and rules.
- [Membership](docs/membership.md): bootstrap, joining, leaving and stale and removed nodes.
- [Specification](spec/SPEC.md): the V1 design.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) to build and test raft-mq.
