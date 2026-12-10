using System.Globalization;
using ReactiveUI.Reactive;

namespace Capacitor.App.Services.LocalSetup;

/// The rows and flags a run's JSON lines drive. Lines only move this forward; the outcome is decided
/// afterwards by <see cref="LocalInstallOutcome.Settle"/>. Unknown events are ignored.
public sealed class LocalSetupProgress(LocalEmbeddingChoice? embeddings = null) : ReactiveObject {
    long _bytes;
    bool _sawRecovery;

    public InstallRow Download   { get; } = new();
    public InstallRow Verify     { get; } = new();
    public InstallRow Install    { get; } = new();
    public InstallRow FirstStart { get; } = new();

    public LocalEmbeddingProgress Embeddings { get; } = new(embeddings);

    /// <summary>
    /// The download the page can already account for, so a run the prefetch started reads as in progress from
    /// the first paint rather than as four rows waiting. Null when it has announced nothing yet, which is still
    /// a download in flight.
    /// </summary>
    public void AnnounceDownload(LocalSetupLine? downloading) {
        if (downloading is null) {
            Download.State = RowState.Running;
            RestateDownload();
        } else {
            Apply(downloading);
        }
    }

    /// The download's own line, naming the size the fetch announced and how much of it has arrived, so a row
    /// that only spins still says what is coming down. Null whenever nothing is downloading.
    public string? DownloadText {
        get {
            if (Download.State != RowState.Running) return null;

            var size = _bytes > 0
                ? $" ({(_bytes / (1024.0 * 1024.0)).ToString("0", CultureInfo.InvariantCulture)} MB)"
                : "";
            var text = $"Downloading the local server{size}…";
            return DownloadFraction is { } fraction ? $"{text} {(int)Math.Round(fraction * 100)}%" : text;
        }
    }

    public double? DownloadFraction {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool Recovering {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool RollingBack {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool Reused {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Plan));
        }
    }

    public string? ServerUrl {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool SawSuccess {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Plan));
        }
    }

    /// The administrator prompt for the Windows service was declined; the server runs while the user is signed in.
    public bool WindowsServiceDeclined {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// The Windows service could not be installed; the server runs while the user is signed in.
    public bool WindowsServiceUnavailable {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? FailedCode {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? FailedClientPath { get; private set; }

    public bool? FailedClientIsDesktopApp { get; private set; }

    public string? FailedMessage {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// `reused`, `recovered` (an earlier setup was finished and this one committed) or `fresh`.
    public string Plan => Reused ? "reused" : _sawRecovery && SawSuccess ? "recovered" : "fresh";

    public void Apply(LocalSetupLine line) {
        if (Embeddings.Apply(line)) {
            FinishInstall();
            return;
        }

        var root = line.Root;
        switch (line.Event) {
            case "recovering":
                _sawRecovery = true;
                Recovering   = true;
                break;
            case "recovered":
                _sawRecovery = true;
                Recovering   = false;
                break;
            case "downloading":
                _bytes           = root.Num("bytes") ?? 0;
                Download.State   = RowState.Running;
                DownloadFraction = Fraction(0);
                break;
            case "download_progress":
                if (root.Num("bytes") is > 0 and var total) _bytes = total;
                Download.State   = RowState.Running;
                DownloadFraction = Fraction(root.Num("received") ?? 0);
                break;
            case "verified" or "unpacked":
                Download.State = RowState.Done;
                Verify.State   = RowState.Done;
                StartInstall();
                break;
            // Not port_chosen: the CLI picks the port before it downloads anything.
            case "starting" or "committing":
                StartFirstStart();
                break;
            case "ready":
                StartFirstStart();
                ServerUrl = root.Str("server_url") ?? ServerUrl;
                break;
            case "reused":
                Reused    = true;
                ServerUrl = root.Str("server_url") ?? ServerUrl;
                AllDone();
                SawSuccess = true;
                break;
            case "committed":
                ServerUrl = root.Str("server_url") ?? ServerUrl;
                AllDone();
                SawSuccess = true;
                break;
            case "windows_service_declined":
                WindowsServiceDeclined = true;
                break;
            case "windows_service_unavailable":
                WindowsServiceUnavailable = true;
                break;
            case "rolling_back":
                RollingBack = true;
                break;
            case "rolled_back":
                RollingBack = false;
                break;
            case "failed":
                FailedCode    = root.Str("code");
                FailedMessage = root.Str("message");
                FailedClientPath = FailedCode == "client_below_floor" ? root.Str("path") : null;
                FailedClientIsDesktopApp = FailedCode == "client_below_floor" ? root.Bool("client_is_desktop_app") : null;
                break;
        }
        this.RaisePropertyChanged(nameof(Plan));
        RestateDownload();
    }

    void RestateDownload() => this.RaisePropertyChanged(nameof(DownloadText));

    /// A run that settled without success leaves nothing in flight.
    public void Halt() {
        foreach (var row in new[] { Download, Verify, Install, FirstStart })
            if (row.State == RowState.Running) row.State = RowState.Pending;
        Embeddings.Halt();
        RestateDownload();
    }

    double? Fraction(long received) => _bytes > 0 ? Math.Clamp((double)received / _bytes, 0, 1) : null;

    void StartInstall() {
        if (Install.State == RowState.Pending) Install.State = RowState.Running;
    }

    // The CLI marks no end of unpacking: the embedding step follows it. A reuse has nothing to install.
    void FinishInstall() {
        if (Install.State == RowState.Running) Install.State = RowState.Done;
    }

    void StartFirstStart() {
        Download.State = RowState.Done;
        Verify.State   = RowState.Done;
        Install.State  = RowState.Done;
        Embeddings.Close();
        if (FirstStart.State == RowState.Pending) FirstStart.State = RowState.Running;
    }

    void AllDone() {
        Download.State   = RowState.Done;
        Verify.State     = RowState.Done;
        Install.State    = RowState.Done;
        Embeddings.Close();
        FirstStart.State = RowState.Done;
    }
}
