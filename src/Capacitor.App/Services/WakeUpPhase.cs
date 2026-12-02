namespace Capacitor.App.Services;

/// Where a pending wake-up stands for the viewer. <see cref="Overdue"/> is one the server still holds after its fire
/// time and settle delay: its agent could not be reached, and it can still be delivered late.
public enum WakeUpPhase { Upcoming, WakingUp, Overdue }
