# Writing a transport plugin

A transport plugin connects raft-mq to another message broker. This page explains what a plugin
must do, how to package it, and how to prove it with the shared conformance tests. The RabbitMQ
plugin, `src/RaftMq.Transport.RabbitMQ`, is the reference implementation: read it beside this page.

You need to know very little about Raft to write a plugin. The engine never asks the broker for
reliability: it only needs payloads moved between nodes of one cluster, quickly, and never to the
wrong place. The wire format is described in [Protocol](protocol.md), but a plugin does not need
it: payloads are opaque bytes.

## What a plugin implements

A plugin implements one interface, `ITransport` in the `RaftMq.Transport` namespace of the
`RaftMq.Core` package:

```csharp
public interface ITransport : IAsyncDisposable
{
    int MaxMessageSize { get; }
    TransportState State { get; }
    event EventHandler<TransportState>? StateChanged;

    Task StartAsync(TransportContext context, CancellationToken ct);
    ValueTask SendAsync(NodeId recipient, ReadOnlyMemory<byte> payload, CancellationToken ct);
    ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct);
}

public sealed record TransportContext(
    string ClusterName,
    NodeId Self,
    Func<InboundMessage, ValueTask> OnMessage);

public readonly record struct InboundMessage(ReadOnlyMemory<byte> Payload);
```

| Member | What it does |
| --- | --- |
| `StartAsync` | Connects to the broker, creates whatever the cluster needs, and starts delivering two kinds of message to `context.OnMessage`: messages sent to `context.Self`, and broadcasts of `context.ClusterName`. Completes once messages arrive. |
| `SendAsync` | Delivers a payload to one node of the same cluster. Used for Raft messages and their answers. |
| `BroadcastAsync` | Delivers a payload to every live node of the same cluster, the sender included. Used for discovery. |
| `MaxMessageSize` | The largest payload, in bytes, the plugin can carry. |
| `State`, `StateChanged` | The connection state: `NotStarted`, `Connected`, `Reconnecting` or `Faulted`. |
| `DisposeAsync` | Stops delivery, frees the node id for another process, and closes the connection. |

Each transport instance serves exactly one node, and it is started at most once. A node owns its
transport: it disposes it when the node stops, and the host creates a new transport for every new
node it starts.

## The contract

These rules are what the engine relies on. The [conformance tests](#test-with-the-conformance-suite)
check each one.

### Delivery

- **Right node, right cluster.** A message sent to a node reaches only that node. A broadcast
  reaches every live node of the cluster, the sender too (the engine ignores its own messages).
  Nodes of a cluster with another name on the same broker never see the traffic, even if the
  names look alike.
- **Loss is fine, misdelivery is not.** You may lose, duplicate, delay or reorder messages: Raft
  resends what matters. Delivering a message to the wrong node or the wrong cluster breaks the
  cluster.
- **No persistence, bounded delivery.** Use the cheapest delivery the broker offers: no publisher
  confirms, no durable queues. Do bound how many delivered messages the plugin holds, though: with
  auto-acknowledged consumers many brokers and clients push as fast as they can, and a node that
  falls behind buffers its inbox in memory without limit. The RabbitMQ plugin acks each message
  once the callback has handled it, with a prefetch (`PrefetchCount`), so the backlog waits in the
  broker, where it expires. A message that waited for
  seconds is worthless, so let the broker expire messages after about twice the longest election
  timeout (the RabbitMQ plugin's `MessageTtl` defaults to 4 seconds). Otherwise a node that comes
  back from a pause wades through a backlog of stale traffic before it sees anything current.
- **Payloads are bytes.** Deliver each payload exactly as it was sent, without changing a byte, and
  never look inside it.

One inbox per node, read by one consumer, is the simplest design: point-to-point messages and
broadcasts both land in it, and the engine does not care in which order they arrive.

### Sending never blocks

`SendAsync` and `BroadcastAsync` must return quickly, whatever the broker or the recipient is
doing. When the message cannot go out now (not connected, broker flow control, a full buffer, a
payload larger than `MaxMessageSize`), **drop it** and count it in a metric of your own. Do not
wait for the broker to recover and do not throw: Raft treats a dropped message like a lost one.

The engine catches and logs anything a send throws, and counts it as a dropped message with the
reason `send_failed`, so a stray exception does not break a node. Throwing is still wrong for
broker trouble, because it costs more than a drop. Throw only for programming errors, such as
sending before `StartAsync`, and throw `OperationCanceledException` when the token is cancelled.

The engine may reuse the payload's buffer once a send returns. If you keep the payload beyond
that, for example in a send queue, copy it.

### Receiving

- Call `context.OnMessage` once per received message. It may be called from any thread, and
  concurrently. The engine only queues the message and returns, so it never blocks and you must
  not rely on it for back-pressure.
- The engine keeps the payload after the callback returns. Hand it a buffer that you never reuse
  or return to a pool.
- Catch and log anything the callback throws, and drop that message. One bad message must not
  stop delivery.
- Drop any message larger than `MaxMessageSize` before you copy it or hand it to the engine, and
  count it in your metric. Do not let a large message close the connection: if your client has a
  limit of its own, keep it at least as large as the broker's, and apply `MaxMessageSize` yourself.
- If you acknowledge messages, acknowledge every one, including dropped ones and ones whose
  callback threw, or delivery stalls once the unacknowledged window is full.

### One process per node id

Two live processes must never both receive one node's messages: that node could vote twice in one
term and break Raft's safety. A second `StartAsync` with a node id that is live elsewhere must
throw `InvalidOperationException`. After the first transport is disposed, the id must be usable
again.

Use whatever exclusive ownership the broker offers. The RabbitMQ plugin declares each node's inbox
as an exclusive queue, so the broker refuses a second consumer, and it deletes the queue on dispose
so the id is free at once.

### Connection loss

Once `StartAsync` has succeeded, a lost connection is the plugin's problem, not the engine's.
Reconnect with exponential backoff and jitter until it works or the transport is disposed, and
recreate what the broker forgot (such as the inbox). Report `Reconnecting` while you try and
`Connected` when messages flow again, and drop sends meanwhile. While reconnecting, the
one-process-per-id rule still holds: if another connection still holds the node's inbox, keep
retrying rather than sharing it.

If the very first connection fails, `StartAsync` throws. The host's start then fails, which tells
the operator at once that the broker is unreachable or the settings are wrong.

### State and events

- `State` is `NotStarted` until `StartAsync` succeeds, `Connected` while messages flow,
  `Reconnecting` while the plugin tries to get them flowing again, and `Faulted` once it has
  given up for good, which normally happens only on `DisposeAsync`.
- Raise `StateChanged` after each change, one at a time and in order. Handlers must not be able to
  stall the plugin: raise it outside your receive and reconnect loops, or catch and log what a
  handler throws.
- raft-mq does not act on the state in V1, and the health check does not read it. It is there for
  applications and dashboards, so keep it accurate.

### Message size

`MaxMessageSize` must not exceed what the broker really carries. When a node starts, the engine
checks that its largest messages fit: a full replication batch (`MaxBatchBytes`, 256 KiB by
default) and a base64-encoded snapshot chunk (`SnapshotChunkBytes`, 256 KiB by default), each with
4 KiB for the envelope and room for the cluster name. With the defaults that is about 350 KiB. A
broker with a smaller limit still works, but users must lower those two settings, and the start
fails with a message saying so.

Check the size in `SendAsync` too, and drop a payload that is too large instead of letting the
broker close the connection over it.

### Cluster names

The cluster name comes from the application and may hold any characters. If the broker restricts
names (length, character set), map the name to valid broker names, or reject it in `StartAsync`
with an `ArgumentException` that says what is allowed. Two different cluster names must never map
to the same broker objects.

## A skeleton

This outline shows the shape of a plugin. Everything that talks to the broker is left out.

```csharp
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using RaftMq;
using RaftMq.Transport;

namespace RaftMq.Transport.Acme;

public sealed class AcmeTransport : ITransport
{
    public const string MeterName = "RaftMq.Transport.Acme";

    private static readonly Meter s_meter = new(MeterName);
    private static readonly Counter<long> s_dropped =
        s_meter.CreateCounter<long>("raftmq.transport.acme.dropped_messages", "{message}");

    private readonly AcmeTransportOptions _options;
    private readonly ILogger _logger;
    private TransportContext? _context;
    private volatile TransportState _state;

    public AcmeTransport(AcmeTransportOptions options, ILogger<AcmeTransport> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        options.Validate();
        _options = options.Clone();
        _logger = logger;
    }

    public event EventHandler<TransportState>? StateChanged;

    public int MaxMessageSize => _options.MaxMessageSize;

    public TransportState State => _state;

    public async Task StartAsync(TransportContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_context is not null)
        {
            throw new InvalidOperationException("The transport is already started.");
        }

        _context = context;

        // Connect, create the cluster's broker objects and this node's exclusive inbox, and start
        // a consumer that calls Deliver for each message. Throw InvalidOperationException if the
        // inbox is held by another live process.
        await Task.CompletedTask;

        _state = TransportState.Connected;
        StateChanged?.Invoke(this, TransportState.Connected);
    }

    public ValueTask SendAsync(NodeId recipient, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        PublishAsync(recipient, payload, ct);

    public ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        PublishAsync(null, payload, ct);

    public ValueTask DisposeAsync()
    {
        // Stop reconnecting, delete the inbox so the node id is free, close the connection.
        _state = TransportState.Faulted;
        StateChanged?.Invoke(this, TransportState.Faulted);
        return ValueTask.CompletedTask;
    }

    private ValueTask PublishAsync(NodeId? recipient, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_context is null)
        {
            throw new InvalidOperationException("The transport has not been started.");
        }

        if (_state != TransportState.Connected || payload.Length > MaxMessageSize)
        {
            s_dropped.Add(1);
            return ValueTask.CompletedTask;
        }

        // Hand the payload to the broker without waiting for the recipient. Copy it first if the
        // client library keeps it after this method returns.
        return ValueTask.CompletedTask;
    }

    // Called by the consumer for each message from the broker, with a buffer of its own.
    private async Task DeliverAsync(byte[] body)
    {
        try
        {
            await _context!.OnMessage(new InboundMessage(body));
        }
        catch (Exception ex)
        {
            // Drop the message and keep consuming.
            _logger.LogError(ex, "The message callback threw; the message was dropped.");
        }
    }
}
```

## Register it with the host

Applications choose a transport on the builder that `AddRaftMq` returns. Give yours a `Use...`
extension method built on `UseTransport`, which takes a factory. The host calls the factory once
for every node it starts (it starts a new node when one is removed), so the factory must return a
new, unstarted transport each time.

```csharp
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RaftMq.Hosting;
using RaftMq.Transport.Acme;

namespace Microsoft.Extensions.DependencyInjection;

public static class AcmeRaftMqBuilderExtensions
{
    public static IRaftMqBuilder UseAcme(this IRaftMqBuilder builder, Action<AcmeTransportOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new AcmeTransportOptions();
        configure(options);
        return builder.UseTransport(provider => new AcmeTransport(
            options,
            provider.GetService<ILogger<AcmeTransport>>() ?? NullLogger<AcmeTransport>.Instance));
    }
}
```

Applications without dependency injection pass a transport to `RaftNodeBuilder.UseTransport`
instead.

Validate options when the transport is created, and throw an `ArgumentException` that names the
bad setting: the host's start then fails with a clear message.

## Conventions

The plugins in this repository follow these conventions. Plugins published elsewhere are welcome to
follow them too, so that users find their way around.

| What | Convention |
| --- | --- |
| Package and project | `RaftMq.Transport.<Broker>`, depending on `RaftMq.Core` and the broker's official .NET client. |
| Namespace | `RaftMq.Transport.<Broker>` for the transport and its options. |
| Registration | `Use<Broker>(this IRaftMqBuilder, Action<<Broker>TransportOptions>)` in the `Microsoft.Extensions.DependencyInjection` namespace. |
| Options | A `<Broker>TransportOptions` class with defaults, a `Validate()` method, and the transport copying the values it was given. |
| Logging | Take an `ILogger<TTransport>`, so its category is the transport's full type name and an application can filter it under `RaftMq.Transport`. Log connection loss and recovery as warnings and information, and per-message trouble at debug level. |
| Metrics | A meter named `RaftMq.Transport.<Broker>` with a counter of dropped outgoing messages, tagged with the reason. |
| Broker objects | Prefix everything with `raftmq.{cluster}.`, so operators can tell raft-mq objects apart. |

A plugin inside this repository must also meet the repository's build rules: it is AOT compatible
(trimming analyzers on), lists its public API in `PublicAPI.Unshipped.txt`, and treats warnings as
errors. Read [CONTRIBUTING.md](../CONTRIBUTING.md) before you start.

## Test with the conformance suite

`tests/RaftMq.Transport.Conformance` holds `TransportConformanceTests`, an abstract xUnit v3 class
with one test per contract rule: delivery to the right node only, broadcasts including the sender,
cluster isolation, unchanged payloads, buffer reuse after a send, sends that do not block when the
recipient stops reading, concurrent sends, the one-process-per-id rule, reuse of an id after
dispose, and reconnecting after the broker drops the connection.

Derive a class from it in your plugin's test project and say how to create a transport:

```csharp
using Microsoft.Extensions.Logging.Abstractions;
using RaftMq.Transport.Conformance;

public sealed class AcmeTransportConformanceTests : TransportConformanceTests
{
    protected override ValueTask<ITransport> CreateTransportAsync() =>
        ValueTask.FromResult<ITransport>(new AcmeTransport(AcmeTestBroker.Options(), NullLogger<AcmeTransport>.Instance));

    // Optional: make the broker drop a node's connection from outside, for the reconnect test.
    // Without this override that test is skipped.
    protected override async ValueTask<bool> ForceDisconnectAsync(string cluster, NodeId node, CancellationToken ct) =>
        await AcmeTestBroker.KillConnectionAsync(cluster, node, ct);
}
```

- `CreateTransportAsync` returns a new, unstarted transport connected to the test broker, as if it
  lived in its own process. The suite disposes every transport it created after each test.
- Every test makes up its own cluster names, so the tests can share one broker and run in
  parallel.
- The suite expects a fault-free path: every message sent to a live node must arrive, exactly
  once, within `DeliveryTimeout` (10 seconds). Override `DeliveryTimeout`, `QuietPeriod` or
  `NonBlockingSendLimit` if your broker is slower.

In this repository, reference the project:

```xml
<ProjectReference Include="../RaftMq.Transport.Conformance/RaftMq.Transport.Conformance.csproj" />
```

The suite is not published as a NuGet package in V1. A plugin in another repository can copy
`TransportConformanceTests.cs` (MIT licensed) into its test project, next to a reference to
`RaftMq.Core` and xUnit v3.

The RabbitMQ plugin's test project, `tests/RaftMq.Transport.RabbitMQ.Tests`, shows the whole setup:
a shared broker from an environment variable, a management API client for `ForceDisconnectAsync`,
and plugin-specific tests beside the conformance suite. Tests that need a broker cannot run in the
repository's main CI test step; see [CONTRIBUTING.md](../CONTRIBUTING.md) for how the RabbitMQ
tests get a broker in CI.

### Beyond the suite

The conformance suite checks the transport on its own. Before you call a plugin done, also run a
real cluster over it: start three nodes with `ExpectInitialMembers(3)`, propose commands, stop the
leader and check that another node takes over, and restart the broker while the cluster runs. Watch
`raftmq.messages.dropped` and your own dropped-message counter while you do (see
[Observability](observability.md)).
