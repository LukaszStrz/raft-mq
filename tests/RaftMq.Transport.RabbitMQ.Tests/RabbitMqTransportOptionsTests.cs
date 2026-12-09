namespace RaftMq.Transport.RabbitMQ.Tests;

public sealed class RabbitMqTransportOptionsTests
{
    [Fact]
    public void Defaults_match_the_spec()
    {
        var options = new RabbitMqTransportOptions();

        options.ConnectionString.Should().Be("amqp://guest:guest@localhost:5672");
        options.MaxMessageSize.Should().Be(16 * 1024 * 1024);
        options.MessageTtl.Should().Be(TimeSpan.FromSeconds(4), "the RPC TTL is 2 x the max election timeout of 2 s");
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
}
