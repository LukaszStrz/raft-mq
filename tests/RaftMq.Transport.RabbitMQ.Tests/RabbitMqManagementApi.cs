using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace RaftMq.Transport.RabbitMQ.Tests;

/// <summary>
/// The broker's management HTTP API, used to break things from outside the transport:
/// <c>RAFTMQ_RABBITMQ_MANAGEMENT_URI</c>, or <c>http://guest:guest@localhost:15672</c>.
/// </summary>
internal static class RabbitMqManagementApi
{
    private static readonly Lazy<HttpClient> s_client = new(CreateClient);

    public static string BaseUri =>
        Environment.GetEnvironmentVariable("RAFTMQ_RABBITMQ_MANAGEMENT_URI") is { Length: > 0 } uri
            ? uri
            : "http://guest:guest@localhost:15672";

    /// <summary>
    /// Force-closes every connection of a node, as the broker does on a restart or an operator's
    /// "close connection". Waits until the broker lists the connection, since its list can lag.
    /// </summary>
    /// <returns><see langword="true"/> when at least one connection was closed.</returns>
    public static async Task<bool> CloseConnectionsAsync(string cluster, NodeId node, CancellationToken ct)
    {
        var name = $"raftmq {cluster} {node}";
        for (var i = 0; i < 100; i++)
        {
            var closed = 0;
            using (var response = await s_client.Value.GetAsync(new Uri("api/connections?columns=name,client_properties", UriKind.Relative), ct))
            {
                response.EnsureSuccessStatusCode();
                using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                foreach (var connection in json.RootElement.EnumerateArray())
                {
                    if (connection.TryGetProperty("client_properties", out var properties)
                        && properties.TryGetProperty("connection_name", out var connectionName)
                        && connectionName.GetString() == name)
                    {
                        using var delete = new HttpRequestMessage(HttpMethod.Delete, new Uri("api/connections/" + Uri.EscapeDataString(connection.GetProperty("name").GetString()!), UriKind.Relative));
                        delete.Headers.Add("X-Reason", "raft-mq reconnect test");
                        using var deleted = await s_client.Value.SendAsync(delete, ct);
                        deleted.EnsureSuccessStatusCode();
                        closed++;
                    }
                }
            }

            if (closed > 0)
            {
                return true;
            }

            await Task.Delay(100, ct);
        }

        return false;
    }

    /// <summary>
    /// Tells whether the broker has a queue with this name in the default vhost.
    /// </summary>
    public static async Task<bool> QueueExistsAsync(string queue, CancellationToken ct)
    {
        using var response = await s_client.Value.GetAsync(new Uri("api/queues/%2F/" + Uri.EscapeDataString(queue), UriKind.Relative), ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }

        response.EnsureSuccessStatusCode();
        return true;
    }

    /// <summary>
    /// Reads how many messages a queue in the default vhost holds: ready for delivery, and delivered
    /// but not yet acked. The broker refreshes these statistics every few seconds.
    /// </summary>
    public static async Task<(long Ready, long Unacked)> QueueMessageCountsAsync(string queue, CancellationToken ct)
    {
        using var response = await s_client.Value.GetAsync(new Uri("api/queues/%2F/" + Uri.EscapeDataString(queue), UriKind.Relative), ct);
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = json.RootElement;
        return (
            root.TryGetProperty("messages_ready", out var ready) ? ready.GetInt64() : 0,
            root.TryGetProperty("messages_unacknowledged", out var unacked) ? unacked.GetInt64() : 0);
    }

    private static HttpClient CreateClient()
    {
        var uri = new Uri(BaseUri);
        var client = new HttpClient { BaseAddress = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/") };
        var userInfo = Uri.UnescapeDataString(uri.UserInfo);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(userInfo)));
        return client;
    }
}
