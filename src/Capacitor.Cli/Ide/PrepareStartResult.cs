namespace Capacitor.Cli.Ide;

/// <param name="Runners">This machine first, then the viewer's own remote daemons.</param>
/// <param name="BaseRef">Whether the server takes a base ref to start from; absent when it could not be asked.</param>
internal sealed record PrepareStartResult(StartRunner[] Runners, bool? BaseRef);

/// <param name="Name">The daemon's name, which <c>agents/start</c> takes as its runner.</param>
/// <param name="Local">Whether it is this machine's daemon.</param>
/// <param name="Repositories">Where it can start: this machine's known repositories, or the ones the remote daemon lists.</param>
/// <param name="Vendors">The coding tools it hosts.</param>
/// <param name="Accounts">The vendor accounts it can start under; absent where it starts only under each vendor's default,
/// or the server could not be asked.</param>
/// <param name="Attachments">Whether it fetches attached files before starting.</param>
internal sealed record StartRunner(
    string Name,
    bool Local,
    bool Connected,
    string? Platform,
    string[] Repositories,
    StartVendor[] Vendors,
    StartAccount[]? Accounts,
    bool Attachments);

/// <param name="Family"><c>pty</c>, <c>acp</c> or <c>rpc</c>: how the daemon hosts it.</param>
/// <param name="Models">The runner's own list where it gives one, else the curated one. An empty model starts the vendor's
/// default, and any other id may be typed.</param>
/// <param name="Efforts">The levels a model with no list of its own takes.</param>
/// <param name="PermissionModes">Absent for a vendor that takes none.</param>
/// <param name="CodexSandboxes">Absent for any vendor but <c>codex</c>.</param>
/// <param name="CodexApprovals">Absent for any vendor but <c>codex</c>.</param>
internal sealed record StartVendor(
    string Id,
    string Label,
    string Family,
    StartModel[] Models,
    string[] Efforts,
    StartChoice[]? PermissionModes,
    StartChoice[]? CodexSandboxes,
    StartChoice[]? CodexApprovals);

internal sealed record StartModel(string Id, string Label, string[] Efforts);

internal sealed record StartChoice(string Id, string Label);

internal sealed record StartAccount(string Id, string Vendor, string Label, string? Email);
