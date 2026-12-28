using Capacitor.App.ViewModels.Onboarding;

namespace Capacitor.App.Services.Onboarding;

/// <summary>What the wizard's funnel reads off the daemon enabler.</summary>
readonly record struct WizardDaemonState(bool Satisfied, bool Busy, DaemonRow Row);
