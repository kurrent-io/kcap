using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>A server that lets a daemon register and answers nothing else, as one older than the daemon's other calls
/// does.</summary>
public sealed class DaemonHubHost : IAsyncDisposable {
    readonly WebApplication _app;

    DaemonHubHost(WebApplication app) {
        _app = app;
        Url  = app.Urls.Single();
    }

    public string Url { get; }

    public static async Task<DaemonHubHost> StartAsync() {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR().AddJsonProtocol(o => o.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

        var app = builder.Build();
        app.MapHub<DaemonHub>("/hubs/sessions");
        await app.StartAsync();

        return new DaemonHubHost(app);
    }

    public async ValueTask DisposeAsync() {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    sealed class DaemonHub : Hub {
        public void DaemonConnect(JsonElement connect) => Context.Items["daemon"] = connect;
    }
}
