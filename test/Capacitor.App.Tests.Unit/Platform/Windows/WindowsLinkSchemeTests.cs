using System.Runtime.Versioning;
using Capacitor.App.Platform.Windows;
using Microsoft.Win32;
using TUnit.Core.Enums;

namespace Capacitor.App.Tests.Unit.Platform.Windows;

public class WindowsLinkSchemeTests {
    [Test]
    public async Task A_registered_command_names_the_executable_it_starts() {
        const string exe = @"C:\Users\u\AppData\Local\kcap\current\kcap-desktop.exe";

        await Assert.That(WindowsLinkScheme.ExecutableOf(WindowsLinkScheme.CommandFor(exe))).IsEqualTo(exe);
        await Assert.That(WindowsLinkScheme.ExecutableOf(@"C:\other.exe %1")).IsNull();
        await Assert.That(WindowsLinkScheme.ExecutableOf(null)).IsNull();
    }

    [Test, RunOn(OS.Windows)]
    [SupportedOSPlatform("windows")]
    public async Task Registering_points_kcap_links_at_the_app_and_uninstalling_that_copy_removes_it() {
        var classes = $@"Software\kcap-test-{Guid.NewGuid():N}";
        try {
            WindowsLinkScheme.Register(@"C:\kcap\current\kcap-desktop.exe", classes);

            using (var scheme = Registry.CurrentUser.OpenSubKey($@"{classes}\kcap")!) {
                await Assert.That(scheme.GetValue("URL Protocol")).IsEqualTo("");
                using var command = scheme.OpenSubKey(@"shell\open\command")!;
                await Assert.That(command.GetValue("")).IsEqualTo("\"C:\\kcap\\current\\kcap-desktop.exe\" \"%1\"");
            }

            WindowsLinkScheme.Unregister(@"C:\elsewhere\current", classes);
            await Assert.That(Registry.CurrentUser.OpenSubKey($@"{classes}\kcap")).IsNotNull();

            WindowsLinkScheme.Unregister(@"C:\kcap\current", classes);
            await Assert.That(Registry.CurrentUser.OpenSubKey($@"{classes}\kcap")).IsNull();
        } finally {
            Registry.CurrentUser.DeleteSubKeyTree(classes, throwOnMissingSubKey: false);
        }
    }
}
