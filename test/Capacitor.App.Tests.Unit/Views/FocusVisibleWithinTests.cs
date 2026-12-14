using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Capacitor.App.Views;

namespace Capacitor.App.Tests.Unit.Views;

[NotInParallel("AvaloniaSession")]
public class FocusVisibleWithinTests {
    sealed class Rig : IDisposable {
        public Window Window { get; }
        public Border Owner { get; }
        public Button Inside { get; } = new() { Content = "Inside" };
        public TextBox Field { get; } = new();
        public Button Outside { get; } = new() { Content = "Outside" };

        public Rig() {
            Owner = new Border { Child = new StackPanel { Children = { Inside, Field } } };
            FocusVisibleWithin.SetIsEnabled(Owner, true);
            Window = new Window { Width = 320, Height = 200, Content = new StackPanel { Children = { Outside, Owner } } };
            Window.Show();
            Pump();
        }

        public bool Shown => Owner.Classes.Contains(FocusVisibleWithin.Class);

        public void Click(Control target) {
            var centre = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(centre, MouseButton.Left);
            Window.MouseUp(centre, MouseButton.Left);
            Pump();
        }

        public void Pump() {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public void Dispose() => Window.Close();
    }

    [Test]
    public Task A_click_on_a_control_inside_leaves_the_owner_unmarked() => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig();
        rig.Click(rig.Inside);
        await Assert.That(rig.Inside.IsFocused).IsTrue();
        await Assert.That(rig.Shown).IsFalse();
    });

    [Test]
    public Task Keyboard_focus_inside_marks_the_owner_until_focus_leaves() => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig();
        rig.Outside.Focus(NavigationMethod.Tab);
        rig.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        rig.Pump();
        await Assert.That(rig.Inside.IsFocused).IsTrue();
        await Assert.That(rig.Shown).IsTrue();

        rig.Click(rig.Outside);
        await Assert.That(rig.Shown).IsFalse();
    });

    [Test]
    public Task A_text_field_inside_marks_the_owner_however_it_got_focus() => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig();
        rig.Click(rig.Field);
        await Assert.That(rig.Field.IsFocused).IsTrue();
        await Assert.That(rig.Shown).IsTrue();

        rig.Click(rig.Inside);
        await Assert.That(rig.Shown).IsFalse().Because("a click moved focus from the field to a button");
    });

    [Test]
    public Task Turning_it_off_unmarks_the_owner() => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig();
        rig.Inside.Focus(NavigationMethod.Tab);
        rig.Pump();
        await Assert.That(rig.Shown).IsTrue();

        FocusVisibleWithin.SetIsEnabled(rig.Owner, false);
        rig.Outside.Focus(NavigationMethod.Pointer);
        rig.Inside.Focus(NavigationMethod.Tab);
        rig.Pump();
        await Assert.That(rig.Shown).IsFalse();
    });
}
