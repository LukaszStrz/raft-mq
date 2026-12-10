namespace RaftMq.Transport.RabbitMQ.Tests;

public sealed class RabbitMqReconnectBackoffTests
{
    private static readonly TimeSpan Initial = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Max = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(0, 250)]
    [InlineData(1, 500)]
    [InlineData(2, 1000)]
    [InlineData(4, 4000)]
    [InlineData(5, 5000)]
    [InlineData(1000, 5000)]
    [InlineData(int.MaxValue, 5000)]
    public void Delay_doubles_per_attempt_up_to_the_maximum(int attempt, int fullMilliseconds)
    {
        var full = TimeSpan.FromMilliseconds(fullMilliseconds);

        RabbitMqReconnectBackoff.Delay(attempt, Initial, Max, jitter: 1).Should().Be(full);
        RabbitMqReconnectBackoff.Delay(attempt, Initial, Max, jitter: 0).Should().Be(full / 2);
    }

    [Fact]
    public void Jitter_spreads_the_delay_between_half_and_all_of_it()
    {
        var delays = Enumerable.Range(0, 100)
            .Select(i => RabbitMqReconnectBackoff.Delay(2, Initial, Max, i / 100.0))
            .ToList();

        delays.Should().OnlyContain(d => d >= TimeSpan.FromMilliseconds(500) && d < TimeSpan.FromMilliseconds(1000));
        delays.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void Negative_attempt_counts_as_the_first()
    {
        RabbitMqReconnectBackoff.Delay(-1, Initial, Max, jitter: 1).Should().Be(Initial);
    }
}
