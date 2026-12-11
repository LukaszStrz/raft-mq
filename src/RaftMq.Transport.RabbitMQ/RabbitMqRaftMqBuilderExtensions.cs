using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RaftMq.Hosting;
using RaftMq.Transport.RabbitMQ;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Runs the node that <see cref="RaftMqServiceCollectionExtensions.AddRaftMq"/> registers over RabbitMQ.
/// </summary>
public static class RabbitMqRaftMqBuilderExtensions
{
    /// <summary>
    /// Runs the node over a RabbitMQ broker. The host creates a new <see cref="RabbitMqTransport"/>
    /// for every node it starts, logging through the service provider's <see cref="ILoggerFactory"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Sets the broker connection and inbox settings. It runs once, here.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// Invalid settings fail the host's start with an <see cref="ArgumentException"/> naming the setting.
    /// </remarks>
    public static IRaftMqBuilder UseRabbitMq(this IRaftMqBuilder builder, Action<RabbitMqTransportOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new RabbitMqTransportOptions();
        configure(options);
        return builder.UseTransport(provider => new RabbitMqTransport(
            options,
            provider.GetService<ILogger<RabbitMqTransport>>() ?? NullLogger<RabbitMqTransport>.Instance));
    }
}
