using RaftMq.Samples.Dashboard.Monitoring;

namespace RaftMq.Samples.Dashboard.Tests;

public sealed class ControlUrlTests
{
    [Theory]
    [InlineData("http://127.0.0.1:5101", "http://127.0.0.1:5101/")]
    [InlineData("http://localhost:5101/", "http://localhost:5101/")]
    [InlineData("http://[::1]:5101", "http://[::1]:5101/")]
    [InlineData("http://10.0.0.5:5101", null)]
    [InlineData("http://example.com:5101", null)]
    [InlineData("https://127.0.0.1:5101", null)]
    [InlineData("file:///etc/passwd", null)]
    [InlineData("not a url", null)]
    public void Only_plain_loopback_control_urls_are_polled(string announced, string? expected) =>
        (ClusterMonitor.LoopbackUrl(announced)?.ToString()).Should().Be(expected);
}
