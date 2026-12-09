using RaftMq.Storage;

namespace RaftMq.Tests.Storage;

public sealed class InMemoryStorageContractTests : RaftStorageContractTests
{
    protected override ValueTask<IRaftStorage> CreateStorageAsync() =>
        ValueTask.FromResult<IRaftStorage>(new InMemoryStorage());
}

public sealed class InMemoryStorageTests
{
    [Fact]
    public void Is_not_durable()
    {
        new InMemoryStorage().IsDurable.Should().BeFalse();
    }
}
