# RaftMq.Core

The Raft consensus engine of [raft-mq](https://github.com/LukaszStrz/raft-mq). Nodes talk to each
other through a message queue (RabbitMQ, Kafka, ...) instead of direct connections, so instances of
a service can form one Raft cluster without a list of peers.

This package holds the engine, the transport contract that broker plugins implement, the JSON wire
serializer and an in-memory transport for tests. Add a transport plugin, such as
[RaftMq.Transport.RabbitMQ](https://www.nuget.org/packages/RaftMq.Transport.RabbitMQ), to run a
cluster over a real broker.

> raft-mq is under active development and has not reached 1.0. Public APIs can still change between
> `0.x` releases.

## Links

- [Documentation](https://github.com/LukaszStrz/raft-mq/blob/main/docs/README.md)
- [Source code and issues](https://github.com/LukaszStrz/raft-mq)
- [Specification](https://github.com/LukaszStrz/raft-mq/blob/main/spec/SPEC.md)
- [Release notes](https://github.com/LukaszStrz/raft-mq/releases)

## License

[MIT](https://github.com/LukaszStrz/raft-mq/blob/main/LICENSE)
