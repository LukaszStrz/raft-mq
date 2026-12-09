using RaftMq.Messages;

namespace RaftMq.Tests.Messages;

public sealed class ProtocolVersionTests
{
    [Fact]
    public void Current_is_1_0()
    {
        ProtocolVersion.Current.Major.Should().Be(1);
        ProtocolVersion.Current.Minor.Should().Be(0);
        ProtocolVersion.Current.ToString().Should().Be("1.0");
    }

    [Theory]
    [InlineData("1.0", 1, 0)]
    [InlineData("0.7", 0, 7)]
    [InlineData("12.345", 12, 345)]
    public void Parses_major_minor(string text, int major, int minor)
    {
        var version = ProtocolVersion.Parse(text);

        version.Should().Be(new ProtocolVersion(major, minor));
        version.ToString().Should().Be(text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.")]
    [InlineData(".1")]
    [InlineData("1.0.0")]
    [InlineData(" 1.0")]
    [InlineData("+1.0")]
    [InlineData("-1.0")]
    [InlineData("1.x")]
    [InlineData("99999999999.0")]
    public void Rejects_anything_else(string? text)
    {
        ProtocolVersion.TryParse(text, out var version).Should().BeFalse();
        version.Should().Be(default(ProtocolVersion));
    }

    [Fact]
    public void Parse_throws_on_bad_input()
    {
        var parse = () => ProtocolVersion.Parse("1");

        parse.Should().Throw<FormatException>();
    }

    [Fact]
    public void Rejects_negative_components()
    {
        var negativeMajor = () => new ProtocolVersion(-1, 0);
        var negativeMinor = () => new ProtocolVersion(1, -1);

        negativeMajor.Should().Throw<ArgumentOutOfRangeException>();
        negativeMinor.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Equality_compares_both_components()
    {
        (new ProtocolVersion(1, 0) == ProtocolVersion.Current).Should().BeTrue();
        (new ProtocolVersion(1, 1) != ProtocolVersion.Current).Should().BeTrue();
        new ProtocolVersion(1, 0).GetHashCode().Should().Be(ProtocolVersion.Current.GetHashCode());
        ProtocolVersion.Current.Equals((object)new ProtocolVersion(1, 0)).Should().BeTrue();
        ProtocolVersion.Current.Equals("1.0").Should().BeFalse();
    }
}
