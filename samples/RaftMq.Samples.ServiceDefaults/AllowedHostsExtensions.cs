using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Host header filtering for the sample apps, against DNS rebinding: a page on an attacker's domain
/// that resolves to 127.0.0.1 still sends its own domain as the Host header, so the app refuses it
/// with 400.
/// </summary>
/// <remarks>
/// ASP.NET Core's host filtering middleware is already on in both sample apps, but with no
/// <c>AllowedHosts</c> setting it accepts every host. <see cref="UseDefaultAllowedHosts{TBuilder}"/>
/// fills in a local list only when <c>AllowedHosts</c> is not set, so <c>--AllowedHosts "a;b"</c> (or
/// the <c>AllowedHosts</c> environment variable) replaces it, and <c>--AllowedHosts "*"</c> turns the
/// check off. The middleware ignores the port.
/// </remarks>
public static class AllowedHostsExtensions
{
    /// <summary>The configuration key the host filtering middleware reads.</summary>
    public const string AllowedHostsKey = "AllowedHosts";

    /// <summary>
    /// Sets <c>AllowedHosts</c> to <paramref name="localHosts"/> when it is not configured. In a GitHub
    /// Codespace, the forwarded-port domain (<c>*.app.github.dev</c>) is added too, so the app still
    /// opens through the codespace's private port forwarding.
    /// </summary>
    public static TBuilder UseDefaultAllowedHosts<TBuilder>(this TBuilder builder, params string[] localHosts)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(localHosts);
        if (string.IsNullOrWhiteSpace(builder.Configuration[AllowedHostsKey]))
        {
            builder.Configuration[AllowedHostsKey] = string.Join(';', DefaultAllowedHosts(builder.Configuration, localHosts));
        }

        return builder;
    }

    /// <summary>
    /// <paramref name="localHosts"/>, plus <c>*.&lt;domain&gt;</c> when the configuration (environment
    /// variables included) says it runs in a GitHub Codespace: <c>CODESPACES=true</c> and
    /// <c>GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN=&lt;domain&gt;</c>, as Codespaces sets them.
    /// </summary>
    private static IEnumerable<string> DefaultAllowedHosts(IConfiguration configuration, IEnumerable<string> localHosts)
    {
        foreach (var host in localHosts)
        {
            yield return host;
        }

        var domain = configuration["GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN"]?.Trim().Trim('.');
        if (string.Equals(configuration["CODESPACES"], "true", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(domain))
        {
            yield return "*." + domain;
        }
    }
}
