using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

public sealed class ConfigurationPayloadTests
{
    [Fact]
    public void Configuration_round_trips()
    {
        var configuration = new ClusterConfiguration([A, B, C], [L], [D, E]);

        var decoded = ConfigurationPayload.Decode(ConfigurationPayload.Encode(configuration));

        decoded.Should().Be(configuration);
        decoded.Voters.Should().Equal(A, B, C);
        decoded.Learners.Should().Equal(L);
        decoded.Tombstones.Should().Equal(D, E);
    }

    [Fact]
    public void Empty_configuration_round_trips()
    {
        ConfigurationPayload.Decode(ConfigurationPayload.Encode(ClusterConfiguration.Empty)).Should().Be(ClusterConfiguration.Empty);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 7 })]
    [InlineData(new byte[] { 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 255, 255, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0 })]
    public void Malformed_payload_is_rejected(byte[] payload)
    {
        ConfigurationPayload.TryDecode(payload, out _).Should().BeFalse();
        FluentActions.Invoking(() => ConfigurationPayload.Decode(payload)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Payload_that_breaks_a_configuration_rule_is_rejected()
    {
        // A voter that is also a learner.
        var payload = ConfigurationPayload.Encode(new ClusterConfiguration([A], [B], []));
        payload[1 + 4 + 15] = 2;

        ConfigurationPayload.TryDecode(payload, out _).Should().BeFalse();
    }
}
