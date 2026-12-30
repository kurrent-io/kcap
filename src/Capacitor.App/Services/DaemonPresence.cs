namespace Capacitor.App.Services;

public enum DaemonPresence {
    /// Its pid file names a live process, or cannot be read.
    MayBeRunning,
    /// It has removed its pid file, so a stop command no longer finds it, but its process is still alive.
    Ending,
    Gone,
}
