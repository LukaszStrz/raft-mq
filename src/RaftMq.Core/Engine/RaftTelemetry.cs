using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <summary>
/// The instruments of one <see cref="Meter"/> named <see cref="RaftMqDiagnostics.MeterName"/>,
/// shared by every node that reports to it. Observable instruments read the nodes registered with
/// <see cref="Track"/>.
/// </summary>
internal sealed class RaftMetrics
{
    private static readonly ConditionalWeakTable<Meter, RaftMetrics> ByMeter = new();
    private static readonly Lazy<RaftMetrics> SharedMetrics = new(() => For(new Meter(RaftMqDiagnostics.MeterName, RaftTelemetry.Version)));

    private static readonly string[] RoleNames = ["follower", "pre_candidate", "candidate", "leader", "learner"];
    private static readonly RaftRole[] Roles = [RaftRole.Follower, RaftRole.PreCandidate, RaftRole.Candidate, RaftRole.Leader, RaftRole.Learner];

    private readonly ConcurrentDictionary<RaftNode, byte> _nodes = new();

    private RaftMetrics(Meter meter)
    {
        Meter = meter;
        MessagesSent = meter.CreateCounter<long>("raftmq.messages.sent", "{message}", "Messages handed to the transport.");
        MessagesReceived = meter.CreateCounter<long>("raftmq.messages.received", "{message}", "Messages of this cluster received from other nodes.");
        MessagesDropped = meter.CreateCounter<long>("raftmq.messages.dropped", "{message}", "Messages dropped on the way in or out.");
        Elections = meter.CreateCounter<long>("raftmq.elections", "{election}", "Elections the node started as a candidate.");
        ProposalDuration = meter.CreateHistogram(
            "raftmq.proposal.duration",
            "s",
            "Time from a proposal to its outcome.",
            tags: null,
            advice: new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30],
            });
        meter.CreateObservableGauge("raftmq.node.term", () => Observe(static n => n.Term), "{term}", "The node's current term.");
        meter.CreateObservableGauge("raftmq.node.role", ObserveRoles, "{role}", "1 for the node's role, 0 for the other roles.");
        meter.CreateObservableGauge("raftmq.log.commit_index", () => Observe(static n => n.CommitIndex), "{entry}", "The highest index the node knows to be committed.");
        meter.CreateObservableGauge("raftmq.log.applied_index", () => Observe(static n => n.AppliedIndex), "{entry}", "The highest index the node has applied.");
        meter.CreateObservableGauge("raftmq.log.last_index", () => Observe(static n => n.LastLogIndex), "{entry}", "The index of the last entry in the node's log.");
        meter.CreateObservableGauge("raftmq.log.entries", () => Observe(static n => n.LastLogIndex - n.LogBaseIndex), "{entry}", "The number of entries in the log after the snapshot.");
    }

    /// <summary>
    /// Gets the instruments of the process-wide meter, for nodes started without a meter factory.
    /// </summary>
    public static RaftMetrics Shared => SharedMetrics.Value;

    public Meter Meter { get; }

    public Counter<long> MessagesSent { get; }

    public Counter<long> MessagesReceived { get; }

    public Counter<long> MessagesDropped { get; }

    public Counter<long> Elections { get; }

    public Histogram<double> ProposalDuration { get; }

    /// <summary>
    /// Gets the instruments of the meter <paramref name="factory"/> hands out for raft-mq.
    /// </summary>
    public static RaftMetrics For(IMeterFactory factory) =>
        For(factory.Create(new MeterOptions(RaftMqDiagnostics.MeterName) { Version = RaftTelemetry.Version }));

    private static RaftMetrics For(Meter meter) => ByMeter.GetValue(meter, static m => new RaftMetrics(m));

    /// <summary>
    /// Starts reporting the node's gauges.
    /// </summary>
    public void Track(RaftNode node) => _nodes.TryAdd(node, 0);

    /// <summary>
    /// Stops reporting the node's gauges.
    /// </summary>
    public void Untrack(RaftNode node) => _nodes.TryRemove(node, out _);

    /// <summary>
    /// Gets the name of a message type as a tag value, such as <c>append_entries</c>.
    /// </summary>
    public static string TypeName(MessageType type) => MessageTypeNames.Of(type);

    private IEnumerable<Measurement<long>> Observe(Func<RaftNode, long> value)
    {
        foreach (var node in _nodes.Keys)
        {
            yield return new Measurement<long>(value(node), node.MetricTags);
        }
    }

    private IEnumerable<Measurement<int>> ObserveRoles()
    {
        foreach (var node in _nodes.Keys)
        {
            var role = node.Role;
            for (var i = 0; i < Roles.Length; i++)
            {
                yield return new Measurement<int>(
                    Roles[i] == role ? 1 : 0,
                    [.. node.MetricTags, new KeyValuePair<string, object?>("raftmq.role", RoleNames[i])]);
            }
        }
    }

    private static class MessageTypeNames
    {
        private static readonly string[] Names = Enum.GetValues<MessageType>().Select(Snake).ToArray();

        public static string Of(MessageType type) =>
            (uint)type < (uint)Names.Length ? Names[(int)type] : "unknown";

        private static string Snake(MessageType type)
        {
            var name = type.ToString();
            var builder = new System.Text.StringBuilder(name.Length + 4);
            for (var i = 0; i < name.Length; i++)
            {
                if (char.IsUpper(name[i]) && i > 0)
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(name[i]));
            }

            return builder.ToString();
        }
    }
}

/// <summary>
/// The activity source and names raft-mq traces proposals with.
/// </summary>
internal static class RaftTelemetry
{
    public const string ProposeActivity = "raftmq.propose";
    public const string ForwardedProposeActivity = "raftmq.propose.forwarded";

    public static readonly string Version =
        typeof(RaftTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    public static readonly ActivitySource Source = new(RaftMqDiagnostics.ActivitySourceName, Version);

    /// <summary>
    /// Starts an activity without making it the current one, so that it does not leak into the
    /// caller's context (or the node's loop) when the method that started it returns.
    /// </summary>
    /// <param name="name">The activity's name.</param>
    /// <param name="kind">The activity's kind.</param>
    /// <param name="root">Whether to ignore the current activity and start a new trace.</param>
    public static Activity? StartDetached(string name, ActivityKind kind, bool root)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var previous = Activity.Current;
        if (root)
        {
            Activity.Current = null;
        }

        var activity = Source.StartActivity(name, kind);
        Activity.Current = previous;
        return activity;
    }

    /// <summary>
    /// Ends a proposal's activity with its outcome.
    /// </summary>
    public static void Stop(Activity? activity, string outcome, Exception? error)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag("raftmq.proposal.outcome", outcome);
        if (error is not null)
        {
            activity.SetTag("error.type", error.GetType().FullName);
            activity.SetStatus(ActivityStatusCode.Error, error.Message);
        }

        activity.Stop();
    }

    /// <summary>
    /// Gets the outcome tag of a proposal that ended with <paramref name="error"/>, or applied
    /// if <see langword="null"/>.
    /// </summary>
    public static string Outcome(Exception? error) => error switch
    {
        null => "applied",
        NotLeaderException => "not_leader",
        ProposalOutcomeUnknownException => "unknown",
        _ => "failed",
    };
}
