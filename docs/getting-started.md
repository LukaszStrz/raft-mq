# Getting started

This guide builds a small console app, starts three copies of it against one RabbitMQ broker, and
uses the cluster they form as a replicated key-value store. It takes about ten minutes.

You need:

- The .NET 10 or .NET 11 SDK.
- A RabbitMQ broker. The quickest is Docker:

  ```sh
  docker run -d --rm --name rabbitmq -p 127.0.0.1:5672:5672 -p 127.0.0.1:15672:15672 rabbitmq:4-management
  ```

  From a clone of the repository, `docker compose -f samples/docker-compose.yml up -d --wait` starts
  the same broker. The management UI at <http://localhost:15672> (user `guest`, password `guest`) shows the
  exchanges and queues the nodes create.

## 1. Create the app

```sh
dotnet new console -n Quickstart
cd Quickstart
dotnet add package Microsoft.Extensions.Hosting
dotnet add package RaftMq.Transport.RabbitMQ
```

`RaftMq.Transport.RabbitMQ` brings in `RaftMq.Core`, which holds the engine.

> Until the first release is on nuget.org, reference the projects from a clone of the repository
> instead of the package:
> `dotnet add reference ../raft-mq/src/RaftMq.Transport.RabbitMQ/RaftMq.Transport.RabbitMQ.csproj`.

## 2. Register a node

Replace `Program.cs` with:

```csharp
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RaftMq;
using RaftMq.Hosting;

var builder = Host.CreateApplicationBuilder(args);

builder.Services
    .AddRaftMq(options =>
    {
        options.ClusterName = "quickstart";
        options.Bootstrap = BootstrapMode.ExpectInitialMembers(3);
    })
    .UseRabbitMq(rabbit => rabbit.ConnectionString = "amqp://guest:guest@localhost:5672")
    .UseStateMachine<KeyValueStateMachine>();

using var host = builder.Build();
await host.StartAsync();

var node = host.Services.GetRequiredService<IRaftNode>();
var store = host.Services.GetRequiredService<IStateMachineAccessor<KeyValueStateMachine>>();
node.LeaderChanged += (_, e) => Console.WriteLine($"Leader: {e.Leader?.ToString() ?? "none"} (term {e.Term})");

Console.WriteLine($"Node {node.Id} started. Type key=value to write, key to read, or an empty line to quit.");
while (Console.ReadLine() is { Length: > 0 } line)
{
    try
    {
        if (line.Split('=', 2) is [var key, var value])
        {
            var previous = await node.ProposeAsync(KeyValueStateMachine.SetCommand(key, Encoding.UTF8.GetBytes(value)));
            Console.WriteLine($"Set {key} (previous value: '{Encoding.UTF8.GetString(previous.Span)}')");
        }
        else
        {
            await node.ReadBarrierAsync();
            Console.WriteLine(store.Current.TryGetValue(line, out var stored)
                ? $"{line} = {Encoding.UTF8.GetString(stored.Span)}"
                : $"{line} is not set");
        }
    }
    catch (NotLeaderException)
    {
        Console.WriteLine("No leader yet. Are all three nodes running?");
    }
}

await host.StopAsync();
```

What each part does:

- `AddRaftMq` registers one Raft node, run by a hosted service. Every node with the same
  `ClusterName` on the same broker belongs to the same cluster.
- `BootstrapMode.ExpectInitialMembers(3)` (the default, written out here) makes the first three
  nodes wait for each other and form the cluster together. See [Membership](membership.md#bootstrap).
- `UseRabbitMq` picks the transport. All traffic between nodes goes through the broker.
- `UseStateMachine<KeyValueStateMachine>()` picks the replicated state. `KeyValueStateMachine` ships
  with `RaftMq.Core` for demos and simple use; real apps usually [write their own](#write-your-own-state-machine).
- Storage is not set, so the node keeps its log in memory and gets a new id on every start. That is
  fine for this guide; see [Storage](concepts.md#storage) before you deploy.
- `ProposeAsync` replicates a command through the leader and returns the state machine's result
  once the command is committed (stored by a majority of voters) and applied. Any node can propose:
  a follower forwards the command to the leader.
- `ReadBarrierAsync` waits until this node's state includes everything committed before the call,
  so the read that follows is up to date (linearizable).

## 3. Run three nodes

Open three terminals in the project folder and run `dotnet run` in each. Each prints its id, and
once all three are up they elect a leader. The host also logs what the node does (forming the
cluster, elections) between these lines:

```text
Node e1d3f2850cde54bffd55e0d75fe8d6fa started. Type key=value to write, key to read, or an empty line to quit.
Leader: f522cfe00f1ab3dc1e8ebca37225909f (term 1)
```

Type `color=blue` in one terminal and `color` in another:

```text
color=blue
Set color (previous value: '')
```

```text
color
color = blue
```

Things to try:

- **Fail over.** Close the leader's terminal with an empty line. It leaves the cluster gracefully
  and hands leadership to another node, which prints a new `Leader:` line.
- **Kill a node.** With three nodes running (start a new copy after the fail-over test), kill one
  process, for example with `kill -9` or Task Manager. Ctrl+C would not do: like an empty line, it
  stops the node gracefully. The other two keep serving, since two of three voters are a majority.
  The killed node stays a voter for now, because the cluster never drops below `MinVoters` (3 by
  default) voters. Start another copy: once it has been promoted, the leader demotes the dead node
  and, after `StaleNodeTimeout` (30 seconds by default), removes it.
- **Join.** Start a fourth copy. The leader adds it as a learner and promotes it to voter once it
  has caught up. Read `color` on it to see the replicated state.

Proposals and reads fail with `NotLeaderException` while there is no leader, for example before
three nodes have started or for a second or two after the leader dies.

## Run it with Aspire

The repository's sample comes with a dashboard that starts, kills and watches nodes for you. With
Docker running and the [Aspire CLI](https://aspire.dev/get-started/install-cli/) installed, run
this from the root of a clone of the repository:

```sh
aspire run
```

It starts RabbitMQ and the raft-mq dashboard. Open the `dashboard` link in the Aspire dashboard,
press **Start cluster**, and kill the leader to watch a new election. The Aspire dashboard shows
every node's logs, raft-mq metrics and traces. See
[the samples README](../samples/README.md#run-it-with-aspire) for a tour. Without Docker or the .NET
SDK on your machine, you can run it in a private
[GitHub Codespace](../samples/README.md#run-it-in-github-codespaces) instead.

## Write your own state machine

A state machine is the state your cluster replicates. The engine calls it with every committed
command, in the same order on every node. Implement `IStateMachine`:

```csharp
using System.Buffers.Binary;
using RaftMq;

public sealed class CounterStateMachine : IStateMachine
{
    private long _value;

    public long Value => Volatile.Read(ref _value);

    public static byte[] AddCommand(long amount)
    {
        var command = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(command, amount);
        return command;
    }

    public ValueTask<ReadOnlyMemory<byte>> ApplyAsync(LogEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Payload.Length != 8)
        {
            // Thrown on every node alike, and the state is unchanged: this is the command's outcome.
            throw new FormatException("An add command is 8 bytes.");
        }

        var value = Value + BinaryPrimitives.ReadInt64LittleEndian(entry.Payload.Span);
        Volatile.Write(ref _value, value);
        var result = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(result, value);
        return ValueTask.FromResult<ReadOnlyMemory<byte>>(result);
    }

    public async ValueTask CreateSnapshotAsync(Stream destination, CancellationToken cancellationToken)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, Value);
        await destination.WriteAsync(bytes, cancellationToken);
    }

    public async ValueTask RestoreSnapshotAsync(Stream source, CancellationToken cancellationToken)
    {
        var bytes = new byte[8];
        await source.ReadExactlyAsync(bytes, cancellationToken);
        Volatile.Write(ref _value, BinaryPrimitives.ReadInt64LittleEndian(bytes));
    }
}
```

Register it with `.UseStateMachine<CounterStateMachine>()`. Its constructor arguments come from the
service provider. Commands and results are opaque bytes to the engine, so you choose their format.

The rules a state machine must follow (details in [Concepts](concepts.md#the-state-machine)):

- **Be deterministic.** The same state and command must give the same new state and result on every
  node. Don't read the clock, random numbers or anything outside the state; if you need a time, use
  `entry.Timestamp`, which the leader stamped.
- **Finish or change nothing.** An exception is the command's result: the proposer's
  `ProposeAsync` throws it, and the state must stay unchanged on every node.
- **Snapshots round-trip.** `RestoreSnapshotAsync` must rebuild exactly the state that
  `CreateSnapshotAsync` wrote, possibly on another node.
- **Don't keep the instance.** The host can replace the node, and with it the state machine (see
  [Removed nodes](membership.md#removed-nodes)). Resolve `IStateMachineAccessor<T>` and read
  `Current` each time.

## Run work on the leader only

Many apps need one instance to do a job, such as a scheduler. Check `IsLeader`, or react to
`LeaderChanged` and `RoleChanged`:

```csharp
node.RoleChanged += (_, e) =>
{
    if (e.Role == RaftRole.Leader)
    {
        Console.WriteLine($"Leading in term {e.Term}: start the job");
    }
    else if (e.PreviousRole == RaftRole.Leader)
    {
        Console.WriteLine("Stopped leading: stop the job");
    }
};
```

Events are raised on the thread pool, one at a time and in order, never on the engine's own loop, so
a handler may block or call `ProposeAsync`. A handler can run after the state it describes has
changed again, so check `node.IsLeader` before acting on old news. Two nodes can briefly both
believe they lead (an old leader that has not yet heard of a new term); only the real leader can
commit, so fence leader-only side effects through `ProposeAsync` when two runs at once would hurt.

## Handle an unknown outcome

If `ProposeAsync` is cancelled, or the leader changes before the command is applied, it throws
`ProposalOutcomeUnknownException`: the command may or may not be applied. Retry with the
exception's `ProposalId` and the cluster applies the command at most once:

```csharp
static async Task<ReadOnlyMemory<byte>> ProposeWithRetryAsync(IRaftNode node, byte[] command, CancellationToken cancellationToken)
{
    try
    {
        return await node.ProposeAsync(command, cancellationToken);
    }
    catch (ProposalOutcomeUnknownException e) when (e.ProposalId is { } id)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            try
            {
                return await node.ProposeAsync(command, id, cancellationToken);
            }
            catch (Exception retry) when (retry is NotLeaderException
                or ProposalOutcomeUnknownException { ProposalId: not null })
            {
                // No leader known yet, or the outcome is still unknown: try again with the same id.
            }
        }
    }
}
```

A retry is safe within `ProposalRetryWindow` (1 minute by default) and only on the node that issued
the id. Once the window has passed, the retry throws `ProposalOutcomeUnknownException` with a
`null` `ProposalId`, and the loop above ends with it.

## Next steps

- Keep state across restarts with [file storage](concepts.md#storage).
- Look up every setting in [Configuration](configuration.md).
- Learn how nodes join, leave and are removed in [Membership](membership.md).
