using Avalonia;
using Capacitor.App.Services;

namespace Capacitor.App.Tests.Unit.Services;

public class SettingsPlacementTests {
    static readonly Size Room = new(1920, 1040);

    [Test]
    public async Task At_100_percent_the_window_has_its_unscaled_size() =>
        await Assert.That(SettingsPlacement.Size(1.0, Room)).IsEqualTo(new Size(860, 640));

    [Test]
    public async Task A_larger_text_size_grows_the_window_with_it() =>
        await Assert.That(SettingsPlacement.Size(1.5, Room)).IsEqualTo(new Size(1290, 960));

    [Test]
    public async Task A_smaller_text_size_keeps_the_unscaled_size() =>
        await Assert.That(SettingsPlacement.Size(0.8, Room)).IsEqualTo(new Size(860, 640));

    [Test]
    public async Task The_window_never_outgrows_the_work_area() =>
        await Assert.That(SettingsPlacement.Size(1.5, new Size(1200, 700))).IsEqualTo(new Size(1200, 700));

    [Test]
    public async Task A_work_area_smaller_than_the_unscaled_size_is_filled_exactly() =>
        await Assert.That(SettingsPlacement.Size(1.0, new Size(800, 600))).IsEqualTo(new Size(800, 600));

    /// The main window on an external monitor to the right of the primary one: settings opens over it there.
    [Test]
    public async Task The_window_opens_centred_over_its_owner_on_the_owners_screen() {
        var external = new ScreenArea(new PixelRect(1920, 0, 2560, 1440), new PixelRect(1920, 25, 2560, 1415), 1.0);
        var owner = new PixelRect(2200, 200, 1400, 900);

        var position = SettingsPlacement.CentreOver(owner, new Size(860, 640), external);

        await Assert.That(position).IsEqualTo(new PixelPoint(2470, 330));
    }

    [Test]
    public async Task The_owners_screen_scaling_sizes_the_frame_being_centred() {
        var retina = new ScreenArea(new PixelRect(-2880, 0, 2880, 1800), new PixelRect(-2880, 50, 2880, 1750), 2.0);
        var owner = new PixelRect(-2880, 50, 2880, 1750);

        var position = SettingsPlacement.CentreOver(owner, new Size(860, 640), retina);

        await Assert.That(position).IsEqualTo(new PixelPoint(-2300, 285));
    }

    /// An owner near a screen edge would push a larger window off it.
    [Test]
    public async Task The_window_stays_inside_the_owners_work_area() {
        var screen = new ScreenArea(new PixelRect(1920, 0, 1920, 1080), new PixelRect(1920, 0, 1920, 1040), 1.0);
        var owner = new PixelRect(3400, 900, 400, 120);

        var position = SettingsPlacement.CentreOver(owner, new Size(860, 640), screen);

        await Assert.That(position).IsEqualTo(new PixelPoint(3840 - 860, 1040 - 640));
    }

    [Test]
    public async Task A_window_larger_than_the_work_area_starts_at_its_near_edge() {
        var screen = new ScreenArea(new PixelRect(0, 0, 800, 600), new PixelRect(0, 0, 800, 600), 1.0);

        var position = SettingsPlacement.CentreOver(new PixelRect(0, 0, 800, 600), new Size(860, 640), screen);

        await Assert.That(position).IsEqualTo(new PixelPoint(0, 0));
    }

    /// Growing with the text size near the bottom-right of the screen pulls the window back inside it.
    [Test]
    public async Task A_grown_window_is_pulled_back_inside_the_work_area() {
        var screen = new ScreenArea(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.0);

        var position = SettingsPlacement.Inside(new PixelPoint(900, 300), new Size(1290, 960), screen);

        await Assert.That(position).IsEqualTo(new PixelPoint(630, 80));
    }

    [Test]
    public async Task A_window_that_already_fits_keeps_its_position() {
        var screen = new ScreenArea(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.0);

        var position = SettingsPlacement.Inside(new PixelPoint(530, 200), new Size(860, 640), screen);

        await Assert.That(position).IsEqualTo(new PixelPoint(530, 200));
    }
}
