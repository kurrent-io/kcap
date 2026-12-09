namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>How a sign-in authenticates: a browser, a device code, or a server address pasted into the app.</summary>
public enum SigninMode { Browser, Device, Paste }

public static class SigninModes {
    public static string Wire(this SigninMode mode) => mode switch {
        SigninMode.Browser => "browser",
        SigninMode.Device  => "device",
        _                  => "paste",
    };
}
