namespace RaftMq.Transport.RabbitMQ;

/// <summary>
/// Settings for <see cref="RabbitMqTransport"/>.
/// </summary>
public sealed class RabbitMqTransportOptions
{
    /// <summary>
    /// The default for <see cref="ConnectionString"/>: a broker on the local machine with the guest account.
    /// </summary>
    public const string DefaultConnectionString = "amqp://guest:guest@localhost:5672";

    /// <summary>
    /// The default for <see cref="MaxMessageSize"/>: 16 MiB, the RabbitMQ 4.x default
    /// (<c>max_message_size</c>).
    /// </summary>
    public const int DefaultMaxMessageSize = 16 * 1024 * 1024;

    /// <summary>
    /// The largest value <see cref="MaxMessageSize"/> accepts: 512 MiB, the most RabbitMQ allows.
    /// </summary>
    public const int MaxAllowedMessageSize = 512 * 1024 * 1024;

    /// <summary>
    /// The default for <see cref="PrefetchCount"/>: 256 messages.
    /// </summary>
    public const int DefaultPrefetchCount = 256;

    /// <summary>
    /// The default for <see cref="MessageTtl"/>: 4 seconds, twice the default maximum election timeout.
    /// </summary>
    public static readonly TimeSpan DefaultMessageTtl = TimeSpan.FromSeconds(4);

    /// <summary>
    /// The default for <see cref="ReconnectInitialDelay"/>: 250 milliseconds.
    /// </summary>
    public static readonly TimeSpan DefaultReconnectInitialDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The default for <see cref="ReconnectMaxDelay"/>: 5 seconds.
    /// </summary>
    public static readonly TimeSpan DefaultReconnectMaxDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets the AMQP URI of the broker, such as <c>amqp://user:password@host:5672/vhost</c>.
    /// Use the <c>amqps</c> scheme for TLS.
    /// </summary>
    public string ConnectionString { get; set; } = DefaultConnectionString;

    /// <summary>
    /// Gets or sets how long a message waits in a node's inbox before the broker discards it
    /// (the inbox queue's <c>x-message-ttl</c>). Raft messages are worthless once stale, so a node
    /// that returns from a pause is not flooded with an old backlog.
    /// </summary>
    public TimeSpan MessageTtl { get; set; } = DefaultMessageTtl;

    /// <summary>
    /// Gets or sets the largest payload, in bytes, the transport sends or receives. Keep it at or below
    /// the broker's <c>max_message_size</c>. Larger payloads are dropped, outgoing and incoming, so
    /// every node of a cluster should use the same value: a node drops whatever a peer with a larger
    /// value sends above its own limit.
    /// </summary>
    public int MaxMessageSize { get; set; } = DefaultMaxMessageSize;

    /// <summary>
    /// Gets or sets how many delivered messages the node's inbox consumer may hold before it has
    /// handled them (the consumer's <c>basic.qos</c> prefetch). While a node falls behind, the rest
    /// wait in the broker, where <see cref="MessageTtl"/> discards stale ones, instead of piling up
    /// in the node's memory. Between 1 and 65535.
    /// </summary>
    public int PrefetchCount { get; set; } = DefaultPrefetchCount;

    /// <summary>
    /// Gets or sets how long the transport waits before its first attempt to reconnect after it
    /// loses the broker. Each failed attempt doubles the wait, up to <see cref="ReconnectMaxDelay"/>,
    /// and every wait is randomized between half and all of that value, so nodes that lost the
    /// same broker do not reconnect in lockstep.
    /// </summary>
    public TimeSpan ReconnectInitialDelay { get; set; } = DefaultReconnectInitialDelay;

    /// <summary>
    /// Gets or sets the longest wait between two reconnect attempts. The transport keeps trying until
    /// it is disposed.
    /// </summary>
    public TimeSpan ReconnectMaxDelay { get; set; } = DefaultReconnectMaxDelay;

    /// <summary>
    /// Checks that the settings are usable.
    /// </summary>
    /// <exception cref="ArgumentException">A setting is missing or out of range.</exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString)
            || !Uri.TryCreate(ConnectionString, UriKind.Absolute, out var uri)
            || (uri.Scheme != "amqp" && uri.Scheme != "amqps"))
        {
            throw new ArgumentException(
                "ConnectionString must be an absolute amqp:// or amqps:// URI.",
                nameof(ConnectionString));
        }

        if (MessageTtl < TimeSpan.FromMilliseconds(1) || MessageTtl.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentException(
                $"MessageTtl must be between 1 ms and {int.MaxValue} ms, but was {MessageTtl}.",
                nameof(MessageTtl));
        }

        if (MaxMessageSize is < 1 or > MaxAllowedMessageSize)
        {
            throw new ArgumentException(
                $"MaxMessageSize must be between 1 and {MaxAllowedMessageSize} bytes, but was {MaxMessageSize}.",
                nameof(MaxMessageSize));
        }

        if (PrefetchCount is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentException(
                $"PrefetchCount must be between 1 and {ushort.MaxValue}, but was {PrefetchCount}.",
                nameof(PrefetchCount));
        }

        if (ReconnectInitialDelay < TimeSpan.FromMilliseconds(1) || ReconnectInitialDelay.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentException(
                $"ReconnectInitialDelay must be between 1 ms and {int.MaxValue} ms, but was {ReconnectInitialDelay}.",
                nameof(ReconnectInitialDelay));
        }

        if (ReconnectMaxDelay < ReconnectInitialDelay || ReconnectMaxDelay.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentException(
                $"ReconnectMaxDelay must be between ReconnectInitialDelay ({ReconnectInitialDelay}) and {int.MaxValue} ms, but was {ReconnectMaxDelay}.",
                nameof(ReconnectMaxDelay));
        }
    }
}
