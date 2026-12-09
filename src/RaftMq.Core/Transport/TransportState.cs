namespace RaftMq.Transport;

/// <summary>
/// The connection state of an <see cref="ITransport"/>.
/// </summary>
public enum TransportState
{
    /// <summary>The transport is connected to the broker and carries messages.</summary>
    Connected = 0,

    /// <summary>The transport lost the broker and retries with backoff. Messages are dropped meanwhile.</summary>
    Reconnecting = 1,

    /// <summary>The transport gave up and will not carry messages again.</summary>
    Faulted = 2,
}
