namespace RaftMq.Tests;

public sealed class NodeIdTests
{
    private const string Low = "00000000000000000000000000000001";
    private const string Mid = "0000000000000000ffffffffffffffff";
    private const string High = "80000000000000000000000000000000";

    [Fact]
    public void New_returns_distinct_non_default_ids()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => NodeId.New()).ToList();

        ids.Should().OnlyHaveUniqueItems();
        ids.Should().NotContain(default(NodeId));
    }

    [Fact]
    public void ToString_is_32_lowercase_hex_digits_and_round_trips()
    {
        var id = NodeId.New();

        var text = id.ToString();

        text.Should().MatchRegex("^[0-9a-f]{32}$");
        NodeId.Parse(text).Should().Be(id);
    }

    [Theory]
    [InlineData("0123456789ABCDEF0123456789abcdef")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("{01234567-89ab-cdef-0123-456789abcdef}")]
    public void Parse_accepts_hex_and_guid_formats_and_keeps_digit_order(string text)
    {
        NodeId.Parse(text).ToString().Should().Be("0123456789abcdef0123456789abcdef");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-id")]
    [InlineData("0123456789abcdef0123456789abcde")]
    [InlineData("0123456789abcdef0123456789abcdef0")]
    [InlineData("00000000000000000000000000000000")]
    [InlineData(" 0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef ")]
    [InlineData("(01234567-89ab-cdef-0123-456789abcdef)")]
    [InlineData("{0x01234567,0x89ab,0xcdef,{0x01,0x23,0x45,0x67,0x89,0xab,0xcd,0xef}}")]
    public void TryParse_rejects_invalid_and_all_zero_ids(string text)
    {
        NodeId.TryParse(text, out var id).Should().BeFalse();
        id.Should().Be(default(NodeId));

        var parse = () => NodeId.Parse(text);
        parse.Should().Throw<FormatException>();
    }

    [Fact]
    public void TryParse_rejects_null()
    {
        NodeId.TryParse(null, out _).Should().BeFalse();
    }

    [Fact]
    public void Ids_have_value_semantics()
    {
        var a = NodeId.Parse(Mid);
        var b = NodeId.Parse(Mid);
        var c = NodeId.Parse(High);

        a.Should().Be(b);
        (a == b).Should().BeTrue();
        (a != c).Should().BeTrue();
        a.Equals((object)b).Should().BeTrue();
        a.Equals((object?)null).Should().BeFalse();
        a.GetHashCode().Should().Be(b.GetHashCode());
        new HashSet<NodeId> { a, b, c }.Should().HaveCount(2);
    }

    [Fact]
    public void Ordering_follows_the_text_form()
    {
        var low = NodeId.Parse(Low);
        var mid = NodeId.Parse(Mid);
        var high = NodeId.Parse(High);

        (low < mid).Should().BeTrue();
        (mid < high).Should().BeTrue();
        (high > low).Should().BeTrue();
        (low <= NodeId.Parse(Low)).Should().BeTrue();
        (high >= mid).Should().BeTrue();
        low.CompareTo(NodeId.Parse(Low)).Should().Be(0);
        ((IComparable)low).CompareTo(null).Should().BePositive();
    }

    [Fact]
    public void Ordering_matches_ordinal_order_of_text_for_random_ids()
    {
        var ids = Enumerable.Range(0, 500).Select(_ => NodeId.New()).ToList();

        var byId = ids.Order().Select(id => id.ToString());
        var byText = ids.Select(id => id.ToString()).Order(StringComparer.Ordinal);

        byId.Should().Equal(byText);
    }

    [Fact]
    public void CompareTo_object_rejects_other_types()
    {
        var compare = () => ((IComparable)NodeId.New()).CompareTo("x");

        compare.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void FromEnvironmentOrNew_reads_the_variable()
    {
        var name = UniqueVariableName();
        Environment.SetEnvironmentVariable(name, $" {Mid} ");
        try
        {
            NodeId.FromEnvironmentOrNew(name).Should().Be(NodeId.Parse(Mid));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void FromEnvironmentOrNew_creates_a_new_id_when_the_variable_is_unset()
    {
        var id = NodeId.FromEnvironmentOrNew(UniqueVariableName());

        id.Should().NotBe(default(NodeId));
    }

    [Fact]
    public void FromEnvironmentOrNew_throws_when_the_variable_is_invalid()
    {
        var name = UniqueVariableName();
        Environment.SetEnvironmentVariable(name, "garbage");
        try
        {
            var read = () => NodeId.FromEnvironmentOrNew(name);

            read.Should().Throw<FormatException>().WithMessage($"*{name}*");
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void FromEnvironmentOrNew_uses_RAFTMQ_NODE_ID_by_default()
    {
        NodeId.EnvironmentVariableName.Should().Be("RAFTMQ_NODE_ID");
    }

    private static string UniqueVariableName() => $"RAFTMQ_TEST_{Guid.NewGuid():N}";
}
