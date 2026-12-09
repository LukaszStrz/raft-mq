namespace RaftMq.Tests;

public sealed class NodeIdSetComparerTests
{
    private static readonly NodeId A = NodeId.Parse("0000000000000000000000000000000a");
    private static readonly NodeId B = NodeId.Parse("0000000000000000000000000000000b");
    private static readonly NodeId C = NodeId.Parse("0000000000000000000000000000000c");
    private static readonly NodeId D = NodeId.Parse("0000000000000000000000000000000d");

    private static int Compare(NodeId[] x, NodeId[] y) => NodeIdSetComparer.Instance.Compare(x, y);

    [Fact]
    public void Sets_compare_by_their_sorted_ids_regardless_of_input_order()
    {
        Compare([C, A, B], [B, C, A]).Should().Be(0);
    }

    [Fact]
    public void Set_with_the_lower_first_differing_id_sorts_first()
    {
        // Sorted: {A, C, D} vs {B, C, D}; A < B decides.
        Compare([D, C, A], [B, D, C]).Should().BeNegative();
        Compare([B, D, C], [D, C, A]).Should().BePositive();

        // Sorted: {A, B, D} vs {A, C, D}; second element decides.
        Compare([A, B, D], [A, C, D]).Should().BeNegative();
    }

    [Fact]
    public void A_prefix_sorts_before_the_longer_set()
    {
        Compare([A, B], [A, B, C]).Should().BeNegative();
        Compare([A, B, C], [A, B]).Should().BePositive();
    }

    [Fact]
    public void Duplicates_are_ignored()
    {
        Compare([A, A, B], [B, A]).Should().Be(0);
    }

    [Fact]
    public void Every_node_picks_the_same_lowest_set()
    {
        NodeId[][] sets = [[D, B, C], [C, A, D], [B, D, A]];

        var picks = Enumerable.Range(0, 3)
            .Select(shift => sets.Skip(shift).Concat(sets.Take(shift)).Min(NodeIdSetComparer.Instance))
            .ToList();

        picks.Should().AllSatisfy(set => set.Should().BeEquivalentTo([A, B, D]));
    }

    [Fact]
    public void Null_sorts_first()
    {
        NodeIdSetComparer.Instance.Compare(null, [A]).Should().BeNegative();
        NodeIdSetComparer.Instance.Compare([A], null).Should().BePositive();
        NodeIdSetComparer.Instance.Compare(null, null).Should().Be(0);
    }
}
