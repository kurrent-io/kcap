using Capacitor.Cli.Core.Harness;

namespace Capacitor.App.ViewModels.Onboarding;

/// One product a user turns on: its label and the harnesses behind it, each with its own exclusive
/// plugin-install flag. Order is display AND sequential-install order (Claude first).
internal sealed record AgentVendor(string Label, IReadOnlyList<HarnessId> Members);
