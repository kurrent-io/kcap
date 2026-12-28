using System.Text.Json;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>The answer to a steered session's permission hook. <see cref="Taken"/> false hands the prompt back: the hook
/// records it as its terminal's alone. Otherwise <see cref="Output"/> is what the hook prints for Claude, or null when
/// nobody answered it through kcap and the terminal keeps it.</summary>
internal sealed record SteeringPermissionReply(bool Taken, JsonElement? Output = null);
