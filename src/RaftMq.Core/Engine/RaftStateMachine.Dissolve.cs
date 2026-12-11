namespace RaftMq.Engine;

/// <content>
/// Split bootstrap: the leader's half of the decision to dissolve a cluster that formed beside
/// another one of the same name. On <see cref="AppendDissolve"/> the leader appends a
/// <see cref="LogEntryKind.Dissolve"/> entry and takes no new commands until it commits. The machine
/// only tracks where those entries are; the node decides at the entry's log position when it
/// applies it (see <see cref="SplitBootstrapState"/>).
/// </content>
internal sealed partial class RaftStateMachine
{
    // The indexes of the Dissolve entries the log holds after its base, in order.
    private readonly List<long> _dissolveEntries = [];

    /// <summary>
    /// Gets the index of the last <see cref="LogEntryKind.Dissolve"/> entry in the log after its
    /// base, committed or not, or 0 if there is none.
    /// </summary>
    public long LastDissolveIndex => _dissolveEntries.Count > 0 ? _dissolveEntries[^1] : 0;

    /// <summary>
    /// Gets whether the log holds a <see cref="LogEntryKind.Dissolve"/> entry that is not committed yet.
    /// </summary>
    public bool HasUncommittedDissolve => LastDissolveIndex > CommitIndex;

    private void HandleAppendDissolve(AppendDissolve dissolve, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(dissolve.OtherIncarnation);
        if (Role != RaftRole.Leader || _transferTarget is not null || HasUncommittedDissolve)
        {
            return;
        }

        AppendAsLeader(LogEntryKind.Dissolve, DissolvePayload.Encode(dissolve.OtherIncarnation), now);
        foreach (var (member, progress) in _progress)
        {
            SendAppend(member, progress);
        }
    }

    /// <summary>
    /// Once a <see cref="LogEntryKind.Dissolve"/> entry commits, the leader tells every member at
    /// once instead of with its next heartbeat: if the cluster dissolves, the leader wipes itself as
    /// soon as it applies the entry, and a member that never learns the commit can only give up its
    /// identity after <see cref="RaftTimingOptions.StaleNodeTimeout"/>.
    /// </summary>
    private void AnnounceCommittedDissolve(long commitBefore, DateTimeOffset now)
    {
        if (Role == RaftRole.Leader && _dissolveEntries.Exists(at => at > commitBefore && at <= CommitIndex))
        {
            SendHeartbeats(now);
        }
    }
}
