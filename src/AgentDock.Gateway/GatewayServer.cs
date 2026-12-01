using System.Net;
using AgentDock.Core.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentDock.Gateway;

public sealed class GatewayOptions
{
    public int Port { get; set; } = Store.DefaultGatewayPort;
    public required IGatewayConfigSource Config { get; init; }
    public RequestLog Log { get; init; } = new();

    /// <summary>Overrides the upstream HTTP handler (tests point it at an in-memory mock upstream).</summary>
    public HttpMessageHandler? UpstreamHandler { get; init; }

    /// <summary>Host on ASP.NET Core TestServer instead of Kestrel (tests).</summary>
    public bool UseTestServer { get; init; }

    public Action<IWebHostBuilder>? ConfigureWebHost { get; init; }
}

/// <summary>
/// One loopback gateway for every workspace: <c>http://127.0.0.1:&lt;port&gt;/ws/&lt;wsId&gt;/…</c> (3.3).
/// </summary>
public static class GatewayServer
{
    public static WebApplication Build(GatewayOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (options.UseTestServer)
        {
            options.ConfigureWebHost?.Invoke(builder.WebHost);
        }
        else
        {
            // Loopback only; never 0.0.0.0.
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, options.Port);
                k.Limits.MaxRequestBodySize = 64 * 1024 * 1024;
            });
        }

        var handler = options.UpstreamHandler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(30),
        };
        var http = new HttpClient(handler, disposeHandler: options.UpstreamHandler is null) { Timeout = Timeout.InfiniteTimeSpan };
        var gateway = new GatewayHandler(options.Config, options.Log, http);
        builder.Services.AddSingleton(gateway);

        var app = builder.Build();
        app.Map("/ws/{wsId}/{**rest}", (HttpContext ctx, string wsId, string? rest) => gateway.HandleAsync(ctx, wsId, "/" + (rest ?? "")));
        app.Map("/ws/{wsId}", (HttpContext ctx, string wsId) => gateway.HandleAsync(ctx, wsId, "/"));
        app.MapFallback((HttpContext ctx) => GatewayHandler.Error(ctx, 404, "not_found_error", $"unknown path {ctx.Request.Path}"));
        return app;
    }
}
