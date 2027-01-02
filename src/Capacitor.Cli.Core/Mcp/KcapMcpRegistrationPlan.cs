namespace Capacitor.Cli.Core.Mcp;

/// <summary>What registration does with one agent's config, whatever its format. An entry of the user's that runs the
/// command of a single toolset keeps that toolset: the new servers go without it, so a server turned off stays off, a
/// stricter approval still applies and no tool is offered twice. Once the entry is gone its toolset is back on the server.</summary>
/// <param name="Servers">The entries kcap keeps in the config, each to be written as given.</param>
/// <param name="Removed">The entries of kcap's that go.</param>
public sealed record KcapMcpRegistrationPlan(IReadOnlyList<KcapMcpServer> Servers, IReadOnlyList<string> Removed) {
    /// <summary>Every name whose entry a config writer has to look at.</summary>
    public static readonly IReadOnlyList<string> Names = [.. KcapMcpServers.All.Select(s => s.Name), .. KcapMcpReplacements.ByOldName.Keys];

    /// <param name="servers">What kcap registers with this agent when nothing is in the way.</param>
    public static KcapMcpRegistrationPlan For(IReadOnlyList<KcapMcpServer> servers, IReadOnlyList<KcapMcpEntry> entries) {
        var driver = servers.Select(KcapMcpServers.DriverOf).FirstOrDefault(d => d is not null);
        var users  = entries.Where(e => !IsOldOfKcaps(e)).Where(e => e.Owner is not KcapMcpEntry.Writer.Kcap).ToList();
        var kept   = users.Select(e => KcapMcpReplacements.OldToolset(e.Name, e.Args)).OfType<string>().ToHashSet();

        var planned = servers.Select(s => s.Without(kept)).Where(s => s.Toolsets.Count > 0).ToList();
        users.RemoveAll(e => planned.Any(s => s.Name == e.Name && Runs(e, s)) || servers.Any(s => s.Name == e.Name && Runs(e, s)));
        planned.RemoveAll(s => users.Any(e => e.Name == s.Name));

        // A name the user holds keeps kcap's server from it, so the toolsets it would have brought stay where they are.
        var served = kept.Concat(planned.SelectMany(s => s.Toolsets)).Concat(users.SelectMany(e => KcapMcpServers.ToolsetsIn(e.Args))).ToHashSet();
        foreach (var old in entries.Where(IsOldOfKcaps))
            if (KcapMcpReplacements.OldToolset(old.Name, old.Args) is { } toolset && $"kcap-{toolset}" is var name
                && users.All(e => e.Name != name) && served.Add(toolset))
                planned.Add(KcapMcpReplacements.OldRegistration(name, driver)!);

        return new(planned, [.. entries.Select(e => e.Name).Where(n => users.All(e => e.Name != n) && planned.All(s => s.Name != n))]);

        bool IsOldOfKcaps(KcapMcpEntry e) =>
            e.Owner is not KcapMcpEntry.Writer.User && KcapMcpReplacements.OldToolset(e.Name, e.Args) is not null
         && (e.Owner is KcapMcpEntry.Writer.Kcap || Runs(e, KcapMcpReplacements.OldRegistration(e.Name, driver)!));

        // An entry from before kcap stamped the agent's name on flows has no driver.
        static bool Runs(KcapMcpEntry e, KcapMcpServer s) => e.Owner is KcapMcpEntry.Writer.LooksLikeKcap
            && (e.Args.SequenceEqual(s.Args) || e.Args.SequenceEqual(s.Args.TakeWhile(a => a != KcapMcpServers.DriverArg)));
    }
}
