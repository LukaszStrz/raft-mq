// The sample as an Aspire stack: `aspire run` starts RabbitMQ and the raft-mq dashboard. The dashboard
// starts the Raft nodes itself, as child processes, so they are not Aspire resources; their logs,
// metrics and traces still reach the Aspire dashboard as one OpenTelemetry service per node.
// See samples/README.md, "Run it with Aspire".
var builder = DistributedApplication.CreateBuilder(args);

// A fresh broker on every run: no fixed ports and no data volume. The management plugin serves the UI
// the raft-mq dashboard links to.
var rabbitmq = builder.AddRabbitMQ("rabbitmq")
    .WithManagementPlugin();

builder.AddDotnetProject("dashboard", "../RaftMq.Samples.Dashboard/RaftMq.Samples.Dashboard.csproj")
    .WithReference(rabbitmq)
    .WaitFor(rabbitmq)
    .WithArgs("--rabbitmq-management", rabbitmq.GetEndpoint("management"))
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

await builder.Build().RunAsync();
