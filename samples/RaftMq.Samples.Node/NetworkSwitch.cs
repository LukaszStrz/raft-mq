using RaftMq.Transport;

namespace RaftMq.Samples.Node;

/// <summary>
/// The "pause network" chaos switch. While it is paused, every transport it wraps drops all inbound and
/// outbound messages, so the node is cut off from the cluster as in a network partition while its
/// process keeps running. One switch serves every transport the host creates, including the one of a
/// node that replaces a removed one.
/// </summary>
internal sealed class NetworkSwitch
{
    private long _dropped;
    private volatile bool _paused;

    public bool IsPaused => _paused;

    /// <summary>The number of messages dropped while paused, in both directions.</summary>
    public long DroppedMessageCount => Interlocked.Read(ref _dropped);

    public void Pause() => _paused = true;

    public void Resume() => _paused = false;

    public ITransport Wrap(ITransport inner) => new PausableTransport(inner, this);

    /// <summary>Returns <see langword="true"/>, counting a dropped message, when the switch is paused.</summary>
    internal bool Drop()
    {
        if (!_paused)
        {
            return false;
        }

        Interlocked.Increment(ref _dropped);
        return true;
    }
}
