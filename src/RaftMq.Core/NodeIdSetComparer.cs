namespace RaftMq;

/// <summary>
/// Orders sets of node ids the way the bootstrap handshake breaks ties: each set is sorted, then
/// the sets are compared element by element, and a set that is a prefix of another sorts first.
/// </summary>
internal sealed class NodeIdSetComparer : IComparer<IEnumerable<NodeId>>
{
    public static NodeIdSetComparer Instance { get; } = new();

    private NodeIdSetComparer()
    {
    }

    public int Compare(IEnumerable<NodeId>? x, IEnumerable<NodeId>? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        var left = x.Distinct().Order().ToArray();
        var right = y.Distinct().Order().ToArray();
        return left.AsSpan().SequenceCompareTo(right);
    }
}
