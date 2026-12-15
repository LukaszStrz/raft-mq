namespace RaftMq.Transport.RabbitMQ.Tests;

public sealed class RabbitMqTransportOptionsTests
{
    [Fact]
    public void Defaults_match_the_spec()
    {
        var options = new RabbitMqTransportOptions();

        options.ConnectionString.Should().Be("amqp://guest:guest@localhost:5672");
        options.MaxMessageSize.Should().Be(16 * 1024 * 1024);
        options.PrefetchCount.Should().Be(256);
        options.MessageTtl.Should().Be(TimeSpan.FromSeconds(4), "the RPC TTL is 2 x the max election timeout of 2 s");
        options.ReconnectInitialDelay.Should().Be(TimeSpan.FromMilliseconds(250));
        options.ReconnectMaxDelay.Should().Be(TimeSpan.FromSeconds(5));
        options.Invoking(o => o.Validate()).Should().NotThrow();
    }

    [Theory]
    [InlineData("amqp://localhost")]
    [InlineData("amqps://user:secret@broker.example:5671/vhost")]
    public void Validate_accepts_amqp_uris(string connectionString)
    {
        var options = new RabbitMqTransportOptions { ConnectionString = connectionString };

        options.Invoking(o => o.Validate()).Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("localhost:5672")]
    [InlineData("http://localhost:5672")]
    public void Validate_rejects_a_bad_connection_string(string connectionString)
    {
        var options = new RabbitMqTransportOptions { ConnectionString = connectionString };

        options.Invoking(o => o.Validate()).Should().Throw<ArgumentException>()
            .WithParameterName(nameof(RabbitMqTransportOptions.ConnectionString));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(RabbitMqTransportOptions.MaxAllowedMessageSize + 1)]
    public void Validate_rejects_an_out_of_range_message_size(int size)
    {
        var options = new RabbitMqTransportOptions { MaxMessageSize = size };

        options.Invoking(o => o.Validate()).Should().Throw<ArgumentException>()
            .WithParameterName(nameof(RabbitMqTransportOptions.MaxMessageSize));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Validate_rejects_an_out_of_range_prefetch_count(int count)
    {
        var options = new RabbitMqTransportOptions { PrefetchCount = count };

        options.Invoking(o => o.Validate()).Should().Throw<ArgumentException>()
            .WithParameterName(nameof(RabbitMqTransportOptions.PrefetchCount));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    public void Validate_accepts_a_prefetch_count_in_range(int count)
    {
        var options = new RabbitMqTransportOptions { PrefetchCount = count };

        options.Invoking(o => o.Validate()).Should().NotThrow();
    }

    [Fact]
    public void Validate_rejects_an_out_of_range_ttl()
    {
        foreach (var ttl in new[] { TimeSpan.Zero, TimeSpan.FromMicroseconds(500), TimeSpan.FromSeconds(-1), TimeSpan.FromDays(30) })
        {
            var options = new RabbitMqTransportOptions { MessageTtl = ttl };

            options.Invoking(o => o.Validate()).Should().Throw<ArgumentException>()
                .WithParameterName(nameof(RabbitMqTransportOptions.MessageTtl));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_rejects_an_out_of_range_reconnect_initial_delay(int milliseconds)
    {
        var options = new RabbitMqTransportOptions { ReconnectInitialDelay = TimeSpan.FromMilliseconds(milliseconds) };

        options.Invoking(o => o.Validate()).Should().Throw<ArgumentException>()
            .WithParameterName(nameof(RabbitMqTransportOptions.ReconnectInitialDelay));
    }

    [Fact]
    public void Validate_rejects_a_reconnect_max_delay_below_the_initial_delay()
    {
        var options = new RabbitMqTransportOptions
        {
            ReconnectInitialDelay = TimeSpan.FromSeconds(2),
            ReconnectMaxDelay = TimeSpan.FromSeconds(1),
        };

        options.Invoking(o => o.Validate()).Should().Throw<ArgumentException>()
            .WithParameterName(nameof(RabbitMqTransportOptions.ReconnectMaxDelay));
    }

    [Fact]
    public void Validate_rejects_a_reconnect_delay_too_long_for_a_timer()
    {
        var options = new RabbitMqTransportOptions { ReconnectMaxDelay = TimeSpan.FromDays(30) };

        options.Invoking(o => o.Validate()).Should().Throw<ArgumentException>()
            .WithParameterName(nameof(RabbitMqTransportOptions.ReconnectMaxDelay));
    }

    [Fact]
    public void Validate_accepts_equal_reconnect_delays()
    {
        var options = new RabbitMqTransportOptions
        {
            ReconnectInitialDelay = TimeSpan.FromSeconds(1),
            ReconnectMaxDelay = TimeSpan.FromSeconds(1),
        };

        options.Invoking(o => o.Validate()).Should().NotThrow();
    }
}
