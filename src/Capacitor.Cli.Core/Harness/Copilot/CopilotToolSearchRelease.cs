namespace Capacitor.Cli.Core.Harness.Copilot;

/// <summary>What <see cref="CopilotToolSearch.Release"/> did with the <c>toolSearch</c> setting.</summary>
public enum CopilotToolSearchRelease {
    /// <summary>kcap had set it and it was still on: the key is gone.</summary>
    Reverted,

    /// <summary>It is on, but kcap cannot show it set it, so it stays.</summary>
    LeftOn,

    /// <summary>Not on, or not kcap's to change: nothing to do.</summary>
    NotSet,

    /// <summary>The settings file or kcap's ownership marker could not be updated.</summary>
    Failed
}
