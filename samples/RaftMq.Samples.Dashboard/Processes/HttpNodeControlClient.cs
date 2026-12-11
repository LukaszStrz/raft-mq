using System.Text.Json;

namespace RaftMq.Samples.Dashboard.Processes;

/// <summary>Calls a node's control endpoint over HTTP.</summary>
internal sealed class HttpNodeControlClient(HttpClient http) : INodeControlClient
{
    public Task LeaveAsync(Uri controlUrl, CancellationToken ct) => PostAsync(controlUrl, "leave", ct);

    public Task SetNetworkPausedAsync(Uri controlUrl, bool paused, CancellationToken ct) =>
        PostAsync(controlUrl, paused ? "network/pause" : "network/resume", ct);

    private async Task PostAsync(Uri controlUrl, string path, CancellationToken ct)
    {
        using var response = await http.PostAsync(new Uri(controlUrl, path), content: null, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException(
                $"The node answered {(int)response.StatusCode} {response.ReasonPhrase}: {Detail(body)}",
                inner: null,
                response.StatusCode);
        }
    }

    /// <summary>The <c>detail</c> of a problem details body, else the body itself.</summary>
    internal static string Detail(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String)
            {
                return detail.GetString()!;
            }
        }
        catch (JsonException)
        {
            // Not JSON: show it as it is.
        }

        return body;
    }
}
