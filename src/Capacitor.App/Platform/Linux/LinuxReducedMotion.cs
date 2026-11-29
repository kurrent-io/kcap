using Tmds.DBus.Protocol;

namespace Capacitor.App.Platform.Linux;

/// The desktop's reduced-motion preference from the XDG settings portal.
static class LinuxReducedMotion {
    const string Service = "org.freedesktop.portal.Desktop";
    const string Path = "/org/freedesktop/portal/desktop";
    const uint ReducedValue = 1;

    static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(250);

    public static bool? PrefersReduced() {
        try {
            var read = Task.Run(ReadAsync);
            return read.Wait(Wait) ? read.Result : null;
        } catch (Exception) {
            return null;
        }
    }

    static async Task<bool?> ReadAsync() {
        var connection = DBusConnection.Session;
        var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, Path, "org.freedesktop.portal.Settings", "Read", "ss");
        writer.WriteString("org.freedesktop.appearance");
        writer.WriteString("reduced-motion");
        var value = await connection.CallMethodAsync(writer.CreateMessage(), (m, _) => m.GetBodyReader().ReadVariantValue());
        while (value.Type == VariantValueType.Variant) value = value.GetVariantValue();
        return value.Type == VariantValueType.UInt32 ? value.GetUInt32() == ReducedValue : null;
    }
}
