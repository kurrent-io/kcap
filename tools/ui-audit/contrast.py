#!/usr/bin/env python3
"""WCAG contrast table for the desktop app's Light and Dark themes in src/Capacitor.App/Design/Themes.axaml,
with brush opacities from Palette.axaml beside it.

Exits non-zero when a text pair falls below 4.5:1 or a non-text pair below 3:1.
Usage: python3 tools/ui-audit/contrast.py [path/to/Themes.axaml]
"""
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
THEMES = Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / "src/Capacitor.App/Design/Themes.axaml"
AXAML = THEMES.with_name("Palette.axaml")

SURFACES = ["KcapCanvasBrush", "KcapSurfaceBrush", "KcapSurfaceRaisedBrush"]
TEXT = ["KcapTextBrush", "KcapMutedBrush", "KcapFaintBrush", "KcapPlaceholderBrush"]
STATUS_ROLES = ["Success", "Warning", "Danger", "Info", "Purple", "Activity"]
STATUS_INKS = [f"Kcap{role}Brush" for role in STATUS_ROLES]
STATUS_FILLS = [f"Kcap{role}DimBrush" for role in STATUS_ROLES]
PR_INKS = ["KcapPrOpenBrush", "KcapPrMergedBrush", "KcapPrClosedBrush", "KcapPrMergedTipBrush"]
STATUS_TEXT = ["KcapMutedBrush", "KcapFaintBrush", "KcapDangerBrush", "KcapSuccessBrush", "KcapWarningBrush"]
EDGES = ["KcapFieldBorderBrush", "KcapChoiceBorderBrush", "KcapTopicRailBrush"]


FOCUS_RING = "KcapFocusRingBrush"
FOCUS_SURFACES = [
    *SURFACES, "KcapReadingPaneBrush", "KcapSidePaneBrush", "KcapDeskBrush",
    "KcapCardBrush", "KcapComposerBrush",
]
FOCUS_FILLS = [
    "KcapFieldBrush", "KcapFieldHoverBrush", "KcapSideFieldBrush", "KcapSideChipBrush",
    "KcapSideHoverBrush", "KcapSidePressedBrush", "KcapChipBrush", "KcapChipHoverBrush",
    "KcapChipPressedBrush", "KcapSegmentTrackBrush", "KcapSegmentThumbBrush",
    "KcapControlHoverBrush", "KcapControlPressedBrush", "KcapSelectionBrush",
    "KcapPrimaryBrush", "KcapPrimaryHoverBrush", "KcapPrimaryPressedBrush",
    "KcapDangerFillBrush", "KcapDangerFillHoverBrush", "KcapDangerFillPressedBrush", "KcapTextBrush",
]
ONBOARDING_FOCUS = [
    "OnboardingCanvasBrush", "OnboardingSurfaceBrush", "OnboardingFieldBrush",
    "OnboardingAccentBrush", "OnboardingAccentHoverBrush", "OnboardingAccentWashBrush",
]
XAML_KEY = "{http://schemas.microsoft.com/winfx/2006/xaml}Key"


def rgb(hexvalue, behind=None, opacity=1.0):
    h = hexvalue.lstrip("#")
    if len(h) == 8:
        alpha, h = int(h[:2], 16) / 255, h[2:]
    else:
        alpha = 1.0
    alpha *= opacity
    c = [int(h[i:i + 2], 16) for i in (0, 2, 4)]
    if alpha < 1 and behind is not None:
        c = [round(a * alpha + b * (1 - alpha)) for a, b in zip(c, behind)]
    return c


def luminance(c):
    def lin(v):
        v /= 255
        return v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4
    r, g, b = (lin(v) for v in c)
    return 0.2126 * r + 0.7152 * g + 0.0722 * b


def ratio(a, b):
    la, lb = sorted((luminance(a), luminance(b)), reverse=True)
    return (la + 0.05) / (lb + 0.05)


def apca_lc(foreground, background):
    # APCA-W3 0.0.98G. https://github.com/Myndex/SAPC-APCA/blob/master/documentation/APCA-W3-LaTeX.md
    def screen_luminance(color):
        y = sum(weight * (channel / 255) ** 2.4
                for weight, channel in zip((0.2126729, 0.7151522, 0.0721750), color))
        return y + (0.022 - y) ** 1.414 if y < 0.022 else y

    fg = screen_luminance(foreground)
    bg = screen_luminance(background)
    if abs(bg - fg) < 0.0005:
        return 0.0
    if bg > fg:
        sapc = 1.14 * (bg ** 0.56 - fg ** 0.57)
        return (sapc - 0.027) * 100 if sapc >= 0.1 else 0.0
    sapc = 1.14 * (bg ** 0.65 - fg ** 0.62)
    return (sapc + 0.027) * 100 if sapc <= -0.1 else 0.0


def audit_focus(palette, theme, brand, modern):
    ring = rgb(palette[FOCUS_RING])
    surface_colors = {key: rgb(palette[key]) for key in FOCUS_SURFACES}
    fill_colors = {key: rgb(palette[key]) for key in FOCUS_FILLS}
    onboarding_colors = {
        key: rgb(brand[key], rgb(brand["OnboardingCanvasBrush"])) for key in ONBOARDING_FOCUS
    }
    modern_colors = {}
    for key in ("KcapModernElevatedGlassBrush", "KcapModernWarningGlassBrush"):
        brush = modern[key]
        stops = [brush.attrib["Color"]] if "Color" in brush.attrib else [stop.attrib["Color"] for stop in brush]
        for base in ("KcapDeskBrush", "KcapSurfaceBrush", "KcapSidePaneBrush"):
            for index, stop in enumerate(stops, 1):
                modern_colors[f"{key} stop {index} over {base}"] = rgb(stop, surface_colors[base])

    # The halo and its opaque neighbors use the same fills in both contrast settings.
    # Higher contrast makes Modern glass opaque and strengthens borders outside the gap.
    cases = (
        ("Classic", "standard and higher contrast", {}),
        ("Modern", "standard contrast", modern_colors),
        ("Modern", "higher contrast", {}),
    )
    failed = False
    for look, contrast, extra_surfaces in cases:
        print(f"Focus halo {palette[FOCUS_RING]} · {theme} · {look} · {contrast} (need 3:1)")
        for label, colors in (
            ("background", surface_colors | extra_surfaces),
            ("control", fill_colors),
            ("setup", onboarding_colors),
        ):
            for key, color in colors.items():
                wcag = ratio(ring, color)
                failed |= wcag < 3
                flag = "ok " if wcag >= 3 else "LOW"
                print(f"  {flag} {wcag:5.2f}:1  Lc {apca_lc(ring, color):+6.1f}  {label} {key}")
    return int(failed)


def audit(palette, opacities):
    missing = sorted(set(SURFACES + TEXT + STATUS_INKS + STATUS_FILLS + STATUS_TEXT + PR_INKS + EDGES) - palette.keys())
    if missing:
        print("Missing palette entries: " + ", ".join(missing))
        return 1
    failures = []

    def check(fg, bg, need):
        fill = palette[bg]
        backing_surfaces = SURFACES if len(fill) == 9 and int(fill[1:3], 16) < 255 else [None]
        for surface in backing_surfaces:
            back = rgb(fill, rgb(palette[surface]) if surface else None)
            background = f"{bg} over {surface}" if surface else bg
            r = ratio(rgb(palette[fg], back, opacities.get(fg, 1.0)), back)
            flag = "ok " if r >= need else "LOW"
            print(f"  {flag} {r:5.2f}:1  {fg:28} on {background}")
            if r < need:
                failures.append((fg, background, r, need))

    print("Text on surfaces (need 4.5:1)")
    for bg in SURFACES:
        for fg in [*TEXT, *STATUS_INKS, *PR_INKS]:
            check(fg, bg, 4.5)
    print("Text on status fills (need 4.5:1)")
    for bg in STATUS_FILLS:
        for fg in STATUS_TEXT:
            check(fg, bg, 4.5)
    for fg, bg in zip(STATUS_INKS, STATUS_FILLS):
        if fg not in STATUS_TEXT:
            check(fg, bg, 4.5)
    print("Field edges on surfaces (need 3:1)")
    for bg in SURFACES:
        for fg in EDGES:
            check(fg, bg, 3.0)
    for fill in ["KcapPrimaryBrush", "KcapPrimaryHoverBrush", "KcapPrimaryPressedBrush",
                 "KcapDangerFillBrush", "KcapDangerFillHoverBrush", "KcapDangerFillPressedBrush"]:
        check("KcapOnPrimaryBrush", fill, 4.5)
    for fill in ["KcapControlHoverBrush", "KcapControlPressedBrush"]:
        if fill in palette:
            check("KcapTextBrush", fill, 4.5)
    for role in [*TEXT, *STATUS_INKS, *PR_INKS]:
        check(role, "KcapSelectionBrush", 4.5)
    if failures:
        print(f"\n{len(failures)} pair(s) below the threshold")
        return 1
    return 0


if __name__ == "__main__":
    opacities = {entry.attrib[XAML_KEY]: float(entry.attrib["Opacity"])
                 for entry in ET.parse(AXAML).getroot().iter()
                 if XAML_KEY in entry.attrib and "Opacity" in entry.attrib}
    brand = {entry.attrib[XAML_KEY]: entry.attrib["Color"]
             for entry in ET.parse(THEMES.with_name("Brand.axaml")).getroot() if "Color" in entry.attrib}
    modern = {entry.attrib[XAML_KEY]: {brush.attrib[XAML_KEY]: brush for brush in entry}
              for entry in ET.parse(THEMES.with_name("Modern.axaml")).getroot().iter()
              if entry.attrib.get(XAML_KEY) in ("Light", "Dark")}
    result = 0
    for variant in ET.parse(THEMES).getroot():
        print(f"\n{variant.attrib[XAML_KEY]}")
        palette = {entry.attrib[XAML_KEY]: entry.text.strip() for entry in variant}
        theme = "Light" if variant.attrib[XAML_KEY] == "KcapLightTheme" else "Dark"
        result |= audit(palette, opacities)
        result |= audit_focus(palette, theme, brand, modern[theme])
    sys.exit(result)
