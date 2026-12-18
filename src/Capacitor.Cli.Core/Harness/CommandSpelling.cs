using Capacitor.Cli.Core.Harness.Codex;

namespace Capacitor.Cli.Core.Harness;

/// <summary>The character a harness runs a listed command by.</summary>
public static class CommandSpelling {
    public const char Slash = '/';

    public static char SigilOf(HarnessId? harness) => harness == HarnessId.Codex ? CodexSkills.Sigil : Slash;
}
