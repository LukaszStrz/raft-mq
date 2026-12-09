namespace RaftMq.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void Core_assembly_loads()
    {
        RaftMqInfo.Name.Should().Be("raft-mq");
    }
}
