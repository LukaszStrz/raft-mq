namespace RaftMq.Tests;

public sealed class KeyValueStateMachineTests
{
    private static int _index;

    [Fact]
    public async Task Set_returns_the_previous_value_and_delete_the_removed_one()
    {
        var state = new KeyValueStateMachine();

        (await ApplyAsync(state, KeyValueStateMachine.SetCommand("k", "a"u8))).ToArray().Should().BeEmpty();
        (await ApplyAsync(state, KeyValueStateMachine.SetCommand("k", "b"u8))).ToArray().Should().Equal("a"u8.ToArray());
        state.TryGetValue("k", out var value).Should().BeTrue();
        value.ToArray().Should().Equal("b"u8.ToArray());

        (await ApplyAsync(state, KeyValueStateMachine.DeleteCommand("k"))).ToArray().Should().Equal("b"u8.ToArray());
        (await ApplyAsync(state, KeyValueStateMachine.DeleteCommand("k"))).ToArray().Should().BeEmpty();
        state.TryGetValue("k", out _).Should().BeFalse();
        state.Count.Should().Be(0);
    }

    [Fact]
    public async Task Empty_key_and_value_are_allowed()
    {
        var state = new KeyValueStateMachine();

        await ApplyAsync(state, KeyValueStateMachine.SetCommand(string.Empty, []));

        state.TryGetValue(string.Empty, out var value).Should().BeTrue();
        value.Length.Should().Be(0);
    }

    [Fact]
    public async Task Items_snapshot_does_not_change_as_commands_apply()
    {
        var state = new KeyValueStateMachine();
        await ApplyAsync(state, KeyValueStateMachine.SetCommand("b", "1"u8));
        await ApplyAsync(state, KeyValueStateMachine.SetCommand("a", "2"u8));

        var items = state.Items;
        await ApplyAsync(state, KeyValueStateMachine.DeleteCommand("a"));

        items.Keys.Should().Equal("a", "b");
        state.Items.Keys.Should().Equal("b");
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 0, 0 })]
    [InlineData(new byte[] { 3, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 5, 0, 0, 0, 0x61 })]
    [InlineData(new byte[] { 1, 0xFF, 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 1, 1, 0, 0, 0, 0xFF })]
    [InlineData(new byte[] { 2, 1, 0, 0, 0, 0x61, 0x62 })]
    public async Task Malformed_command_throws_and_changes_nothing(byte[] command)
    {
        var state = new KeyValueStateMachine();
        await ApplyAsync(state, KeyValueStateMachine.SetCommand("a", "1"u8));
        var before = state.Items;

        var apply = () => ApplyAsync(state, command);

        await apply.Should().ThrowAsync<FormatException>();
        state.Items.Should().BeSameAs(before);
    }

    [Fact]
    public async Task Snapshot_restores_the_same_state()
    {
        var state = new KeyValueStateMachine();
        await ApplyAsync(state, KeyValueStateMachine.SetCommand("zeta", "1"u8));
        await ApplyAsync(state, KeyValueStateMachine.SetCommand("ałfa", []));
        await ApplyAsync(state, KeyValueStateMachine.SetCommand("beta", new byte[1000]));
        using var snapshot = new MemoryStream();
        await state.CreateSnapshotAsync(snapshot, TestContext.Current.CancellationToken);

        var restored = new KeyValueStateMachine();
        await ApplyAsync(restored, KeyValueStateMachine.SetCommand("gone", "x"u8));
        snapshot.Position = 0;
        await restored.RestoreSnapshotAsync(snapshot, TestContext.Current.CancellationToken);

        restored.Items.Keys.Should().Equal(state.Items.Keys);
        foreach (var (key, value) in state.Items)
        {
            restored.Items[key].ToArray().Should().Equal(value.ToArray());
        }
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 2, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 1, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 0, 0, 0, 0, 9 })]
    [InlineData(new byte[] { 1, 2, 0, 0, 0, 1, 0, 0, 0, 0x61, 0, 0, 0, 0, 1, 0, 0, 0, 0x61, 0, 0, 0, 0 })]
    public async Task Malformed_snapshot_throws_and_changes_nothing(byte[] snapshot)
    {
        var state = new KeyValueStateMachine();
        await ApplyAsync(state, KeyValueStateMachine.SetCommand("a", "1"u8));
        var before = state.Items;

        var restore = () => state.RestoreSnapshotAsync(new MemoryStream(snapshot), TestContext.Current.CancellationToken).AsTask();

        await restore.Should().ThrowAsync<FormatException>();
        state.Items.Should().BeSameAs(before);
    }

    private static async Task<ReadOnlyMemory<byte>> ApplyAsync(KeyValueStateMachine state, byte[] command) =>
        await state.ApplyAsync(
            new LogEntry(Interlocked.Increment(ref _index), 1, LogEntryKind.Command, DateTimeOffset.UnixEpoch, command),
            TestContext.Current.CancellationToken);
}
