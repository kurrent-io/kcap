using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A cursor factory that starts nothing and answers whether its sessions resume in place.</summary>
internal sealed class InPlaceResumeFactory(bool resumes = true) : IHostedAgentRuntimeFactory {
    public string CliPath => "unused";
    public string Vendor => "cursor";
    public bool SupportsUnattended => false;
    public bool IsAvailable() => true;
    public bool SupportsRestartResume(string? runtimeTransport) => resumes;

    public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) => throw new NotSupportedException();
}
