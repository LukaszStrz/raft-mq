namespace RaftMq.Transport;

/// <summary>
/// The connection state of an <see cref="ITransport"/>.
/// </summary>
public enum TransportState
{
    /// <summary>The transport has not been started yet. This is the <c>default</c> value, so a transport never reports healthy by accident.</summary>
    NotStarted = 0,

    /// <summary>The transport is connected to the broker and carries messages.</summary>
    Connected = 1,

    /// <summary>The transport lost the broker and retries with backoff. Messages are dropped meanwhile.</summary>
    Reconnecting = 2,

    /// <summary>The transport gave up and will not carry messages again.</summary>
    Faulted = 3,
}
