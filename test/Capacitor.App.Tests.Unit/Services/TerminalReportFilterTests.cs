using System.Text;
using Capacitor.App.Services;
using XTerm.Input;

namespace Capacitor.App.Tests.Unit.Services;

/// The reports come from the pane's own emulator in each encoding a program can ask for, so a change in how it
/// encodes a pointer fails here rather than reaching a remote agent.
public class TerminalReportFilterTests {
    const string AnyMotion = "\e[?1003h";

    static readonly string[] Encodings = ["", "\e[?1005h", "\e[?1006h", "\e[?1015h", "\e[?1016h"];

    public static IEnumerable<string> AllEncodings() => Encodings;

    public static IEnumerable<string> WideEncodings() => Encodings.Where(e => e != "");

    static Func<MouseButton, int, int, MouseEventType, KeyModifiers, byte[]> Pane(string encoding) {
        var surface = new XtermTerminalSurface(200, 50);
        surface.Feed(AnyMotion + encoding);
        var engine = surface.Model.Terminal.Engine;
        return (button, col, row, type, modifiers) => Encoding.UTF8.GetBytes(engine.GenerateMouseEvent(button, col, row, type, modifiers));
    }

    [Test]
    [MethodDataSource(nameof(AllEncodings))]
    public async Task A_pointer_moving_with_no_button_held_is_dropped(string encoding) {
        var report = Pane(encoding);

        foreach (var modifiers in new[] { KeyModifiers.None, KeyModifiers.Shift, KeyModifiers.Alt | KeyModifiers.Control,
                     KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Control }) {
            var hover = report(MouseButton.None, 9, 4, MouseEventType.Move, modifiers);

            await Assert.That(hover).IsNotEmpty();
            await Assert.That(TerminalReportFilter.Strip(hover)).IsEmpty();
        }
    }

    /// Past column 95 the legacy encoding reports nothing at all; the others still report, the UTF-8 one with each
    /// coordinate as a two-byte character.
    [Test]
    [MethodDataSource(nameof(WideEncodings))]
    public async Task A_pointer_moving_far_right_and_down_is_dropped(string encoding) {
        var report = Pane(encoding);

        var hover = report(MouseButton.None, 150, 40, MouseEventType.Move, KeyModifiers.None);

        await Assert.That(hover).IsNotEmpty();
        await Assert.That(TerminalReportFilter.Strip(hover)).IsEmpty();
    }

    [Test]
    [MethodDataSource(nameof(AllEncodings))]
    public async Task Clicks_drags_and_the_wheel_go_through_untouched(string encoding) {
        var report = Pane(encoding);

        foreach (var (button, type) in new[] {
                     (MouseButton.Left, MouseEventType.Down), (MouseButton.Left, MouseEventType.Drag),
                     (MouseButton.Left, MouseEventType.Up), (MouseButton.Right, MouseEventType.Down),
                     (MouseButton.Right, MouseEventType.Drag), (MouseButton.Right, MouseEventType.Up),
                     (MouseButton.WheelUp, MouseEventType.WheelUp), (MouseButton.WheelDown, MouseEventType.WheelDown) }) {
            foreach (var modifiers in new[] { KeyModifiers.None, KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Control }) {
                var sent = report(button, 9, 4, type, modifiers);

                await Assert.That(sent).IsNotEmpty();
                await Assert.That(TerminalReportFilter.Strip(sent)).IsEquivalentTo(sent);
            }
        }
    }

    [Test]
    [MethodDataSource(nameof(AllEncodings))]
    public async Task Typing_glued_to_a_hover_survives_it(string encoding) {
        var report = Pane(encoding);
        var hover = report(MouseButton.None, 9, 4, MouseEventType.Move, KeyModifiers.None);

        var stripped = TerminalReportFilter.Strip([.. "ab"u8, .. hover, .. "cé\r"u8]);

        await Assert.That(Encoding.UTF8.GetString(stripped)).IsEqualTo("abcé\r");
    }
}
