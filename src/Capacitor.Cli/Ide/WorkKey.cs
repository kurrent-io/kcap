namespace Capacitor.Cli.Ide;

/// <summary>What a work item is keyed on: an issue or a pull request, by the server's kind, provider and value.</summary>
internal sealed record WorkKey(string Kind, string Provider, string Value);
