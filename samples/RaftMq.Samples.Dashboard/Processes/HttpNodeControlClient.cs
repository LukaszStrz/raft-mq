using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RaftMq.Samples.Dashboard.Monitoring;

namespace RaftMq.Samples.Dashboard.Processes;

/// <summary>Calls a node's control endpoint over HTTP.</summary>
internal sealed class HttpNodeControlClient(HttpClient http) : INodeControlClient
{
    public Task LeaveAsync(Uri controlUrl, CancellationToken ct) => PostAsync(controlUrl, "leave", ct);

    public Task SetNetworkPausedAsync(Uri controlUrl, bool paused, CancellationToken ct) =>
        PostAsync(controlUrl, paused ? "network/pause" : "network/resume", ct);

    public async Task<NodeStatusReport> GetStatusAsync(Uri controlUrl, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri(controlUrl, "status"), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(MonitorJsonContext.Default.NodeStatusReport, ct).ConfigureAwait(false)
            ?? throw new HttpRequestException("The node answered an empty status.");
    }

    public async Task<IReadOnlyDictionary<string, string>> GetItemsAsync(Uri controlUrl, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri(controlUrl, "kv"), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(MonitorJsonContext.Default.DictionaryStringString, ct).ConfigureAwait(false)
            ?? [];
    }

    public async Task<NodeLogReport> GetLogAsync(Uri controlUrl, long? from, int limit, CancellationToken ct)
    {
        var query = from is { } index
            ? string.Create(CultureInfo.InvariantCulture, $"log?from={index}&limit={limit}")
            : string.Create(CultureInfo.InvariantCulture, $"log?limit={limit}");
        using var response = await http.GetAsync(new Uri(controlUrl, query), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(MonitorJsonContext.Default.NodeLogReport, ct).ConfigureAwait(false)
            ?? throw new HttpRequestException("The node answered an empty log.");
    }

    public async Task<string?> WriteAsync(Uri controlUrl, string key, string? value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var url = new Uri(controlUrl, "kv/" + Uri.EscapeDataString(key));
        using var response = value is null
            ? await http.DeleteAsync(url, ct).ConfigureAwait(false)
            : await http.PutAsync(url, new StringContent(value, Encoding.UTF8, "text/plain"), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        var report = await response.Content.ReadFromJsonAsync(MonitorJsonContext.Default.WriteReport, ct).ConfigureAwait(false);
        return report?.Previous;
    }

    private async Task PostAsync(Uri controlUrl, string path, CancellationToken ct)
    {
        using var response = await http.PostAsync(new Uri(controlUrl, path), content: null, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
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
