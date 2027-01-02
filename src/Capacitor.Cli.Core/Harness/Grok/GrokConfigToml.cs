using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Core.Toml;
using Tomlyn.Model;

namespace Capacitor.Cli.Core.Harness.Grok;

public static class GrokConfigToml {
    const string ServersKey = "mcp_servers";
    const string OwnerKey = "KCAP_GROK_MCP_REGISTRATION";

    const string Vendor = "grok";

    static readonly IReadOnlyList<KcapMcpServer> Servers = KcapMcpServers.ForHarness(Vendor);

    public static TomlConfigFile.Outcome RegisterKcapMcpServers(GrokPaths paths, Func<string?>? resolveBinaryPath = null) {
        var command = KcapBinaryCommand.Resolve(resolveBinaryPath);
        // First, so that a server kcap itself turned off does not read as turned off by the user.
        var restored = GrokKcapMcp.Restore(paths);
        var result = TomlConfigFile.Edit(paths.ConfigToml, root => {
            if (root.TryGetValue(ServersKey, out var value) && value is not TomlTable)
                throw new FormatException("Expected a Grok MCP server table.");

            var servers = TomlConfigFile.GetOrAddTable(root, ServersKey);
            var plan = KcapMcpRegistrationPlan.For(Servers, [
                .. KcapMcpRegistrationPlan.Names.Where(servers.ContainsKey).Select(name => Entry(name, servers[name], IsDisabled(root, name)))]);
            var changed = false;
            foreach (var name in plan.Removed) changed |= servers.Remove(name);

            foreach (var server in plan.Servers) {
                var timeout = TimeoutSeconds(server);
                var marker = Fingerprint(command, server.Args, timeout);
                if (servers.TryGetValue(server.Name, out var existing) && OwnedMarker(existing, server.Name) == marker) continue;

                var entry = new TomlTable {
                    ["command"] = command,
                    ["args"] = TomlConfigFile.StringArray(server.Args),
                    ["env"] = new TomlTable { [OwnerKey] = marker },
                };
                if (timeout is { } seconds) entry["tool_timeout_sec"] = seconds;
                servers[server.Name] = entry;
                changed = true;
            }

            return changed;
        });

        return result == TomlConfigFile.Outcome.Failed || restored == TomlConfigFile.Outcome.Unchanged ? result : restored;
    }

    /// <summary>Grok turns a server off in a list beside the entries. Off, one of the old servers counts as changed by the user,
    /// or its tools would be back on the server that replaces it.</summary>
    static KcapMcpEntry Entry(string name, object value, bool disabled) {
        var args  = value is TomlTable table ? TomlConfigFile.Strings(table, "args") : [];
        var owned = OwnedMarker(value, name) is not null && !(disabled && KcapMcpReplacements.OldToolset(name, args) is not null);

        return new(name, args, owned ? KcapMcpEntry.Writer.Kcap : KcapMcpEntry.Writer.User);
    }

    static bool IsDisabled(TomlTable root, string name) =>
        root.TryGetValue("disabled_mcp_servers", out var names) && names is TomlArray disabled && disabled.Contains(name);

    public static bool OwnsAnything(GrokPaths paths) =>
        TomlConfigFile.Read(paths.ConfigToml) is { } root
        && root.TryGetValue(ServersKey, out var value) && value is TomlTable servers
        && KcapMcpRegistrationPlan.Names.Any(name => servers.TryGetValue(name, out var entry) && OwnedMarker(entry, name) is not null);

    /// <summary>Whether Grok runs every toolset, whichever of kcap's servers each is on.</summary>
    public static bool HasEnabledKcapMcpServers(GrokPaths paths) {
        var running = ReadKcapServers(paths).Where(s => s.Enabled && KcapBinaryCommand.IsKcap(s.Command))
            .SelectMany(s => KcapMcpServers.ToolsetsIn([.. s.CommandLine.Skip(1)])).ToHashSet();

        return KcapMcpToolsets.Names.All(running.Contains);
    }

    public static IReadOnlyList<ConfiguredKcapServer> ReadKcapServers(GrokPaths paths) {
        if (TomlConfigFile.Read(paths.ConfigToml) is not { } root || !root.TryGetValue(ServersKey, out var value) || value is not TomlTable servers) return [];

        return [.. KcapMcpRegistrationPlan.Names
            .Where(servers.ContainsKey).Select(name => (Name: name, Entry: servers[name] as TomlTable))
            .Where(s => s.Entry?.TryGetValue("command", out var command) is true && command is string)
            .Select(s => new ConfiguredKcapServer(s.Name, [(string)s.Entry!["command"], .. TomlConfigFile.Strings(s.Entry, "args")],
                !IsDisabled(root, s.Name) && !(s.Entry.TryGetValue("enabled", out var enabled) && enabled is not true)))];
    }

    public static TomlConfigFile.Outcome UnregisterKcapMcpServers(GrokPaths paths) {
        if (!File.Exists(paths.ConfigToml)) return TomlConfigFile.Outcome.Unchanged;

        return TomlConfigFile.Edit(paths.ConfigToml, root => {
            if (!root.TryGetValue(ServersKey, out var value) || value is not TomlTable servers) return false;
            var changed = false;
            foreach (var name in KcapMcpRegistrationPlan.Names) {
                if (servers.TryGetValue(name, out var entry) && OwnedMarker(entry, name) is not null)
                    changed |= servers.Remove(name);
            }
            if (changed && servers.Count == 0) root.Remove(ServersKey);
            return changed;
        });
    }

    static string? OwnedMarker(object? value, string name) {
        if (value is not TomlTable table
            || !table.TryGetValue("env", out var environment) || environment is not TomlTable { Count: 1 } env
            || !env.TryGetValue(OwnerKey, out var owner) || owner is not string marker
            || !table.TryGetValue("command", out var command) || command is not string exe || !KcapBinaryCommand.IsKcap(exe)
            || !table.TryGetValue("args", out var args) || args is not TomlArray array || array.Any(arg => arg is not string))
            return null;

        var hasTimeout = table.TryGetValue("tool_timeout_sec", out var timeout);
        if (table.Count != (hasTimeout ? 4 : 3) || (hasTimeout && timeout is not long)) return null;
        var seconds = (long?)timeout;
        if (marker == Fingerprint(exe, array.Cast<string>(), seconds)) return marker;

        // A kcap that marked its entries "1" had only the old servers.
        return marker == "1" && KcapMcpReplacements.OldRegistration(name, Vendor) is { } old
            && seconds == TimeoutSeconds(old) && array.SequenceEqual(old.Args) ? marker : null;
    }

    static long? TimeoutSeconds(KcapMcpServer server) =>
        server.ToolTimeout is { } timeout ? (long)timeout.TotalSeconds : null;

    // Compare the installed entry with its original values even after the canonical registration changes.
    static string Fingerprint(string command, IEnumerable<string> args, long? timeout) {
        var argv = new JsonArray(args.Select(arg => (JsonNode?)JsonValue.Create(arg)).ToArray());
        var entry = new JsonArray(JsonValue.Create(command), argv, JsonValue.Create(timeout));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.ToJsonString())));
    }
}
