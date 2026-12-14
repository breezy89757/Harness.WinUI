// Harness.WinUI — Licensed under the MIT License.

using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

#pragma warning disable MCPEXP001, MCPEXP002

namespace Harness.Host;

/// <summary>The long-running host: the worker loop plus the MCP endpoint, on this PC only and behind a token.</summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public static class HostServer
{
    /// <param name="port">0 picks a free port.</param>
    public static WebApplication Build(HostPaths paths, JobStore store, JobRunner runner, HostLog log, string token, int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port));

        var broker = new ApprovalBroker(store);
        broker.Asked += (job, tool) =>
        {
            log.Write($"Job {job}: waiting for approval of {tool}.");
            Notifier.Show("背景任務等你核准", $"job {job} 要執行 {tool}", job);
        };
        builder.Services
            .AddSingleton(store).AddSingleton(broker)
            .AddSingleton(new Worker(paths, store, runner, log, broker))
            .AddSingleton<IHostedService>(s => s.GetRequiredService<Worker>());

        builder.Services
            .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "harness-host", Version = "1.0.0" })
            .WithHttpTransport()
            .WithTools<HostTools>()
            .WithTasks(new SqliteTaskStore(paths.Database), o => o.ExecutionModeSelector = context =>
                context.Params?.Name == "watch_job" ? McpTaskExecutionMode.Required : McpTaskExecutionMode.Synchronous);

        var app = builder.Build();
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + token));
        app.Use(async (context, next) =>
        {
            // No web page may talk to this: a browser sends Origin, and a page using DNS rebinding sends its own host name.
            if (context.Request.Headers.ContainsKey("Origin") || context.Request.Host.Host is not ("127.0.0.1" or "localhost"))
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
            else if (!CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()))))
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else
                await next(context);
        });
        app.MapMcp("/mcp");
        return app;
    }
}
