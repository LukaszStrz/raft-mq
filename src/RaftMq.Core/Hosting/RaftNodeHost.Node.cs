using RaftMq.Discovery;

namespace RaftMq.Hosting;

/// <content>
/// The <see cref="IRaftNode"/> the service provider hands out: every member reads or calls the node
/// the host runs now, and the events of every node the host runs are raised again from here, with
/// this object as the sender, so handlers survive a node being replaced.
/// </content>
internal sealed partial class RaftNodeHost : IRaftNode
{
    /// <inheritdoc/>
    public event EventHandler<LeaderChangedEventArgs>? LeaderChanged;

    /// <inheritdoc/>
    public event EventHandler<RoleChangedEventArgs>? RoleChanged;

    /// <inheritdoc/>
    public event EventHandler<MembershipChangedEventArgs>? MembershipChanged;

    /// <inheritdoc/>
    public NodeId Id => Node().Node.Id;

    /// <inheritdoc/>
    public RaftRole Role => Node().Node.Role;

    /// <inheritdoc/>
    public NodeId? LeaderId => Node().Node.LeaderId;

    /// <inheritdoc/>
    public long Term => Node().Node.Term;

    /// <inheritdoc/>
    public ClusterConfiguration Configuration => Node().Node.Configuration;

    /// <inheritdoc/>
    public bool IsLeader => Node().Node.IsLeader;

    /// <inheritdoc/>
    public IReadOnlyList<DiscoveredNode> DiscoveredNodes => Node().Node.DiscoveredNodes;

    /// <inheritdoc/>
    public Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, CancellationToken cancellationToken = default) =>
        Node().Node.ProposeAsync(command, cancellationToken);

    /// <inheritdoc/>
    public Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, ProposalId proposalId, CancellationToken cancellationToken) =>
        Node().Node.ProposeAsync(command, proposalId, cancellationToken);

    /// <inheritdoc/>
    public Task ReadBarrierAsync(CancellationToken cancellationToken = default) =>
        Node().Node.ReadBarrierAsync(cancellationToken);

    /// <summary>
    /// Leaves the cluster gracefully, as <see cref="IRaftNode.LeaveAsync"/> does. Once the leave
    /// completes the host does not start a new node in place of this one.
    /// </summary>
    /// <remarks>
    /// Cancelling only stops the wait: the leave goes on, so the host watches the leave itself
    /// rather than this call. If the leave fails (it times out, the node is the only voter, or it
    /// stopped), the node is still a member and is replaced as usual if it loses its identity later.
    /// </remarks>
    public Task LeaveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var node = Node().Node;
        Volatile.Write(ref _left, 1);
        var leave = node.LeaveAsync(CancellationToken.None);
        _ = leave.ContinueWith(
            static (task, state) => Volatile.Write(ref ((RaftNodeHost)state!)._left, 0),
            this,
            CancellationToken.None,
            TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return leave.WaitAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public Task<RaftLogPage> ReadLogAsync(long fromIndex, int maxCount, CancellationToken cancellationToken = default) =>
        Node().Node.ReadLogAsync(fromIndex, maxCount, cancellationToken);

    /// <inheritdoc/>
    public RaftNodeStatus GetStatus() => Node().Node.GetStatus();

    /// <inheritdoc/>
    public Task AddMemberAsync(NodeId node, CancellationToken cancellationToken = default) =>
        Node().Node.AddMemberAsync(node, cancellationToken);

    /// <inheritdoc/>
    public Task RemoveMemberAsync(NodeId node, CancellationToken cancellationToken = default) =>
        Node().Node.RemoveMemberAsync(node, cancellationToken);

    /// <summary>
    /// Stops the host's node at once, without leaving the cluster; the service provider calls it
    /// when it is disposed, after the host has stopped.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _supervisor.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The supervisor logs its own failures.
        }

        if (Volatile.Read(ref _current) is { } current)
        {
            await StopNodeAsync(current).ConfigureAwait(false);
        }

        _stopping.Dispose();
        _lifecycle.Dispose();
    }

    /// <summary>
    /// Makes <paramref name="next"/> the current node and raises its events from here, and stops
    /// raising the previous node's.
    /// </summary>
    private void Attach(Current next)
    {
        var previous = Interlocked.Exchange(ref _current, next);
        if (previous is not null)
        {
            previous.Node.LeaderChanged -= OnLeaderChanged;
            previous.Node.RoleChanged -= OnRoleChanged;
            previous.Node.MembershipChanged -= OnMembershipChanged;
        }

        next.Node.LeaderChanged += OnLeaderChanged;
        next.Node.RoleChanged += OnRoleChanged;
        next.Node.MembershipChanged += OnMembershipChanged;
    }

    private void OnLeaderChanged(object? sender, LeaderChangedEventArgs e) => LeaderChanged?.Invoke(this, e);

    private void OnRoleChanged(object? sender, RoleChangedEventArgs e) => RoleChanged?.Invoke(this, e);

    private void OnMembershipChanged(object? sender, MembershipChangedEventArgs e) => MembershipChanged?.Invoke(this, e);
}
