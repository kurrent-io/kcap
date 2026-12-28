using Capacitor.Cli.Services;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Tests.Unit.Services;

/// <summary>A Scheduled Task backend that records what the Windows service manager asks of it</summary>
sealed class FakeTaskManager : IServiceManager {
    public readonly HashSet<string> Installed = [];
    public readonly HashSet<string> Running = [];
    public readonly List<string> Calls = [];
    public readonly List<ServiceSpec> Specs = [];
    public bool RefuseUninstall;
    public bool RefuseInstall;
    public bool DaemonStopFails;
    /// <summary>What <see cref="CaptureUnit"/> answers for an installed task; null stands for one that cannot be read.</summary>
    public IUnitCapture? Capture;
    public bool RefusePutBack;
    public bool StartThrows;

    public string Describe() => "fake task";
    public string UnitDirectory => "";
    public IReadOnlyList<GeneratedFile> GenerateFiles(ServiceSpec spec) => [];
    public IReadOnlyList<string> ListInstalled() => [.. Installed];
    public ServiceStatus Status(string serviceId) => new(Installed.Contains(serviceId) ? ServiceState.Running : ServiceState.NotInstalled, null);
    public IReadOnlyDictionary<string, string>? UnitEnvironment(string serviceId) => null;
    public ServiceQuery Query(string serviceId) =>
        new(LabelProbe.Absent, false, Running.Contains(serviceId) ? ServiceState.Running : ServiceState.NotInstalled, null, null);

    public bool Install(ServiceSpec spec, bool startNow, out string? error) {
        Calls.Add(startNow ? $"install {spec.ServiceId}" : $"install {spec.ServiceId} stopped");
        Specs.Add(spec);
        if (RefuseInstall) {
            error = "access is denied";
            return false;
        }
        Installed.Add(spec.ServiceId);
        error = null;
        return true;
    }

    public IUnitCapture? CaptureUnit(string serviceId) => Installed.Contains(serviceId) ? Capture : null;

    public bool PutBackUnit(string serviceId, IUnitCapture capture, out string? error) {
        Calls.Add($"put back {serviceId}");
        if (RefusePutBack || !ReferenceEquals(capture, Capture)) {
            error = "access is denied";
            return false;
        }
        Installed.Add(serviceId);
        error = null;
        return true;
    }

    public void WriteAndBootstrap(ServiceSpec spec) => Install(spec, true, out _);

    public bool Uninstall(string serviceId, out string? error) {
        Calls.Add($"uninstall {serviceId}");
        error = RefuseUninstall ? "task is busy" : null;
        if (!RefuseUninstall) Installed.Remove(serviceId);
        return !RefuseUninstall;
    }

    public bool Start(string serviceId, out string? error) {
        Calls.Add($"start {serviceId}");
        if (StartThrows) throw new InvalidOperationException("schtasks /Run failed (exit 1): access is denied");
        error = null;
        return true;
    }
    public bool Stop(string serviceId, out string? error) { error = null; return true; }
}
