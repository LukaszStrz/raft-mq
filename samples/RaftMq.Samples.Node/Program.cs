using RaftMq.Samples.Node;

// One Raft node with a key/value state machine over RabbitMQ, plus a local HTTP control endpoint.
// See samples/README.md for the command-line options and endpoints.
await using var app = NodeApp.Build(args);
await app.RunAsync();
