# RaftMq.Transport.RabbitMQ

The RabbitMQ transport plugin for [raft-mq](https://github.com/LukaszStrz/raft-mq), a Raft
consensus engine for .NET that runs over a message queue. With this package, instances of a service
that share a RabbitMQ broker and a cluster name find each other and form one Raft cluster, without
a list of peers.

It depends on [RaftMq.Core](https://www.nuget.org/packages/RaftMq.Core), which holds the engine.

> raft-mq is under active development and has not reached 1.0. Public APIs can still change between
> `0.x` releases.

## Links

- [Documentation](https://github.com/LukaszStrz/raft-mq/blob/main/docs/README.md)
- [Source code and issues](https://github.com/LukaszStrz/raft-mq)
- [Specification](https://github.com/LukaszStrz/raft-mq/blob/main/spec/SPEC.md)
- [Release notes](https://github.com/LukaszStrz/raft-mq/releases)

## License

[MIT](https://github.com/LukaszStrz/raft-mq/blob/main/LICENSE)
