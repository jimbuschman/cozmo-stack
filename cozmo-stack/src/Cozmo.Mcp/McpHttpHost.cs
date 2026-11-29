using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cozmo.Mcp;

// Standalone host transport. Each MCP session owns its initialization state,
// request IDs and cancellation namespace. A new worker starts with no sessions.
internal sealed class McpHttpHost : IAsyncDisposable
{
    private sealed record Session(CozmoMcpServer Server, CancellationTokenSource Stop);
    private readonly ConcurrentDictionary<string, Session> sessions = new();
    private readonly Func<CozmoMcpServer> create;
    private readonly WebApplication app;

    internal McpHttpHost(int port, Func<CozmoMcpServer> create)
    {
        this.create = create;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, port);
            server.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
        });
        app = builder.Build();
        app.MapPost("/mcp", Receive);
        app.MapDelete("/mcp", EndSession);
    }

    internal async Task<Uri> StartAsync(CancellationToken token)
    {
        await app.StartAsync(token);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        return new Uri(new Uri(addresses.Addresses.Single()), "/mcp");
    }

    private static bool Local(HttpContext context)
    {
        string host = context.Request.Host.Host;
        string origin = context.Request.Headers.Origin.ToString();
        if ((host == "127.0.0.1" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) &&
            (origin.Length == 0 || Uri.TryCreate(origin, UriKind.Absolute, out var page) &&
                page.Scheme == "http" && page.Host == host && page.Port == context.Request.Host.Port)) return true;
        context.Response.StatusCode = 403;
        return false;
    }

    private async Task Receive(HttpContext context)
    {
        if (!Local(context)) return;
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        using var reader = new StreamReader(context.Request.Body);
        string body = await reader.ReadToEndAsync(context.RequestAborted);
        string? method = null;
        try
        {
            using var rpc = JsonDocument.Parse(body);
            if (rpc.RootElement.ValueKind == JsonValueKind.Object &&
                rpc.RootElement.TryGetProperty("method", out var name) && name.ValueKind == JsonValueKind.String)
                method = name.GetString();
        }
        catch (JsonException) { context.Response.StatusCode = 400; return; }

        var id = context.Request.Headers["Mcp-Session-Id"].ToString();
        bool initialize = method == "initialize" && id.Length == 0;
        Session? session;
        if (initialize) session = new(create(), new());
        else if (id.Length == 0 || !sessions.TryGetValue(id, out session))
        {
            context.Response.StatusCode = id.Length == 0 ? 400 : 404;
            return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, session.Stop.Token);
        using var reply = new StringWriter();
        await session.Server.ReceiveAsync(body, reply, request.Token);
        string message = reply.ToString();
        if (initialize)
        {
            using var response = message.Length == 0 ? null : JsonDocument.Parse(message);
            if (response?.RootElement.TryGetProperty("result", out _) == true)
            {
                id = Guid.NewGuid().ToString("N");
                sessions[id] = session;
                context.Response.Headers["Mcp-Session-Id"] = id;
            }
            else session.Stop.Dispose();
        }
        if (message.Length == 0) { context.Response.StatusCode = 202; return; }
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(message, context.RequestAborted);
    }

    private void EndSession(HttpContext context)
    {
        if (!Local(context)) return;
        if (sessions.TryRemove(context.Request.Headers["Mcp-Session-Id"].ToString(), out var session))
        {
            session.Stop.Cancel();
            context.Response.StatusCode = 204;
        }
        else context.Response.StatusCode = 404;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in sessions.Values) session.Stop.Cancel();
        await app.StopAsync();
        foreach (var session in sessions.Values) session.Stop.Dispose();
        await app.DisposeAsync();
    }
}
