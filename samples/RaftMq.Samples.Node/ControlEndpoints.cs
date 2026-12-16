using Microsoft.AspNetCore.Antiforgery;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RaftMq.Hosting;

namespace RaftMq.Samples.Node;

/// <summary>
/// The node's local HTTP control endpoint: status, key/value reads and writes, a read-only view of
/// the node's Raft log, leave, and the pause/resume network switch. It listens on 127.0.0.1 only and has no authentication: it is a demo
/// control surface for the dashboard and for a person with curl, not an API to expose.
/// </summary>
internal static class ControlEndpoints
{
    /// <summary>The largest value a PUT accepts; the node's own proposal size limit may be lower.</summary>
    public const int MaxValueBytes = 64 * 1024;

    public static void MapControlEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/status", GetStatus);
        app.MapGet("/kv", GetItemsAsync);
        app.MapGet("/kv/{key}", GetItemAsync);
        app.MapGet("/log", LogEndpoint.GetLogAsync);

        // Every request that changes something refuses a browser's cross-origin request. curl and the
        // dashboard's HttpClient send no Origin or Sec-Fetch-Site header, so they are unaffected.
        var changes = app.MapGroup(string.Empty).AddEndpointFilter(RejectCrossOriginAsync);
        changes.MapPut("/kv/{key}", SetAsync);
        changes.MapDelete("/kv/{key}", DeleteAsync);
        changes.MapPost("/leave", LeaveAsync);
        changes.MapPost("/network/pause", (NetworkSwitch network) =>
        {
            network.Pause();
            return Network(network);
        });
        changes.MapPost("/network/resume", (NetworkSwitch network) =>
        {
            network.Resume();
            return Network(network);
        });
    }

    /// <summary>
    /// Against CSRF: refuses with 403 a request that a browser marks as cross-origin, by
    /// <c>Sec-Fetch-Site</c> or by an <c>Origin</c> other than the endpoint's own, through ASP.NET Core's
    /// <see cref="ICsrfProtection"/>. A body-less POST such as <c>/leave</c> is a CORS "simple" request
    /// that any web page could otherwise send; the minimal API handlers carry no antiforgery metadata, so
    /// the framework's own check does not run for them.
    /// </summary>
    private static async ValueTask<object?> RejectCrossOriginAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var result = await http.RequestServices.GetRequiredService<ICsrfProtection>().ValidateAsync(http).ConfigureAwait(false);
        if (!result.IsAllowed)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Cross-origin request refused",
                detail: "The control endpoint does not take changes from web pages of another origin.");
        }

        return await next(context).ConfigureAwait(false);
    }

    private static IResult GetStatus(IRaftNode node, NodeSettings settings, ControlEndpoint endpoint, NetworkSwitch network)
    {
        RaftNodeStatus status;
        try
        {
            status = node.GetStatus();
        }
        catch (InvalidOperationException ex)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, ex);
        }

        return Results.Ok(new StatusResponse(
            Cluster: settings.Cluster,
            Id: status.Id.ToString(),
            Role: status.Role.ToString(),
            Term: status.Term,
            LeaderId: status.LeaderId?.ToString(),
            Voters: [.. status.Configuration.Voters.Select(static id => id.ToString())],
            Learners: [.. status.Configuration.Learners.Select(static id => id.ToString())],
            LastLogIndex: status.LastLogIndex,
            CommitIndex: status.CommitIndex,
            AppliedIndex: status.AppliedIndex,
            IsDegraded: status.IsDegraded,
            SplitBootstrapIncarnations: [.. status.SplitBootstrapIncarnations],
            NetworkPaused: network.IsPaused,
            DroppedWhilePaused: network.DroppedMessageCount,
            Storage: settings.Storage is null ? "memory" : "file",
            ControlUrl: endpoint.Url));
    }

    private static async Task<IResult> GetItemsAsync(
        IRaftNode node,
        IStateMachineAccessor<KeyValueStateMachine> accessor,
        bool? consistent,
        CancellationToken ct) =>
        await RunAsync(async () =>
        {
            await BarrierAsync(node, consistent, ct).ConfigureAwait(false);
            var items = accessor.Current.Items.ToDictionary(static item => item.Key, static item => Decode(item.Value), StringComparer.Ordinal);
            return Results.Ok(items);
        }).ConfigureAwait(false);

    private static async Task<IResult> GetItemAsync(
        string key,
        IRaftNode node,
        IStateMachineAccessor<KeyValueStateMachine> accessor,
        bool? consistent,
        CancellationToken ct) =>
        await RunAsync(async () =>
        {
            await BarrierAsync(node, consistent, ct).ConfigureAwait(false);
            return accessor.Current.TryGetValue(key, out var value)
                ? Results.Text(Decode(value), "text/plain", Encoding.UTF8)
                : Results.NotFound();
        }).ConfigureAwait(false);

    private static async Task<IResult> SetAsync(string key, HttpRequest request, IRaftNode node, CancellationToken ct) =>
        await RunAsync(async () =>
        {
            var value = await ReadValueAsync(request, ct).ConfigureAwait(false);
            if (value is null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status413PayloadTooLarge,
                    detail: $"The value is larger than {MaxValueBytes} bytes.");
            }

            var previous = await node.ProposeAsync(KeyValueStateMachine.SetCommand(key, value), ct).ConfigureAwait(false);
            return Results.Ok(new WriteResponse(key, previous.IsEmpty ? null : Decode(previous)));
        }).ConfigureAwait(false);

    private static async Task<IResult> DeleteAsync(string key, IRaftNode node, CancellationToken ct) =>
        await RunAsync(async () =>
        {
            var previous = await node.ProposeAsync(KeyValueStateMachine.DeleteCommand(key), ct).ConfigureAwait(false);
            return Results.Ok(new WriteResponse(key, previous.IsEmpty ? null : Decode(previous)));
        }).ConfigureAwait(false);

    /// <summary>
    /// Leaves the cluster gracefully, then stops the process once the response is sent: this is the
    /// dashboard's "graceful stop", which works the same on every OS.
    /// </summary>
    private static async Task<IResult> LeaveAsync(IRaftNode node, IHostApplicationLifetime lifetime, HttpResponse response, CancellationToken ct) =>
        await RunAsync(async () =>
        {
            await node.LeaveAsync(ct).ConfigureAwait(false);
            response.OnCompleted(() =>
            {
                lifetime.StopApplication();
                return Task.CompletedTask;
            });
            return Results.Ok(new LeaveResponse(node.Id.ToString(), Stopping: true));
        }).ConfigureAwait(false);

    private static async Task BarrierAsync(IRaftNode node, bool? consistent, CancellationToken ct)
    {
        if (consistent == true)
        {
            await node.ReadBarrierAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Runs a node call and turns the node's documented failures into HTTP problems.</summary>
    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (NotLeaderException ex)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, ex, ex.LeaderId?.ToString());
        }
        catch (ProposalOutcomeUnknownException ex)
        {
            return Problem(StatusCodes.Status504GatewayTimeout, ex);
        }
        catch (TimeoutException ex)
        {
            return Problem(StatusCodes.Status504GatewayTimeout, ex);
        }
        catch (RemoteApplyException ex)
        {
            return Problem(StatusCodes.Status422UnprocessableEntity, ex);
        }
        catch (ArgumentException ex)
        {
            return Problem(StatusCodes.Status400BadRequest, ex);
        }
        catch (InvalidOperationException ex)
        {
            return Problem(StatusCodes.Status409Conflict, ex);
        }
    }

    private static IResult Problem(int statusCode, Exception ex, string? leaderId = null) =>
        Results.Problem(
            statusCode: statusCode,
            title: ex.GetType().Name,
            detail: ex.Message,
            extensions: leaderId is null ? null : new Dictionary<string, object?>(StringComparer.Ordinal) { ["leaderId"] = leaderId });

    private static IResult Network(NetworkSwitch network) =>
        Results.Ok(new NetworkResponse(network.IsPaused, network.DroppedMessageCount));

    /// <summary>Reads the request body, or returns <see langword="null"/> when it exceeds <see cref="MaxValueBytes"/>.</summary>
    private static async Task<byte[]?> ReadValueAsync(HttpRequest request, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxValueBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static string Decode(ReadOnlyMemory<byte> value) => Encoding.UTF8.GetString(value.Span);
}

internal sealed record StatusResponse(
    string Cluster,
    string Id,
    string Role,
    long Term,
    string? LeaderId,
    string[] Voters,
    string[] Learners,
    long LastLogIndex,
    long CommitIndex,
    long AppliedIndex,
    bool IsDegraded,
    string[] SplitBootstrapIncarnations,
    bool NetworkPaused,
    long DroppedWhilePaused,
    string Storage,
    string ControlUrl);

internal sealed record WriteResponse(string Key, string? Previous);

internal sealed record LeaveResponse(string Id, bool Stopping);

internal sealed record NetworkResponse(bool Paused, long DroppedWhilePaused);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(StatusResponse))]
[JsonSerializable(typeof(WriteResponse))]
[JsonSerializable(typeof(LeaveResponse))]
[JsonSerializable(typeof(NetworkResponse))]
[JsonSerializable(typeof(LogResponse))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class ControlJsonContext : JsonSerializerContext;
