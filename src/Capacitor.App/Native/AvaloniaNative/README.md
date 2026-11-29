# Patched Avalonia.Native for macOS

`libAvaloniaNative.patched.dylib` is Avalonia's macOS native library, built from the tag the app
references with every `*.patch` here applied, and loaded in place of the package's copy through
`PatchedAvaloniaNative`.

- `automation-leak.patch` breaks the reference cycle the accessibility bridge builds for every
  control an accessibility client touches (AvaloniaUI/Avalonia#8240): the node holds its element
  strongly, and the element holds the node and the managed peer, whose finalizer is the only thing
  that disposes the node. Without it, each of those controls, its subtree and its DataContext stay
  alive for the life of the process, which in this app means every retired chat tab and PR reader.
  The patch makes the node's owner weak, gives the managed peer a reference to the node of its own
  and lets a fresh element take over a node whose element is gone. Drop it once a release the app
  moves to declares `AvnAutomationNode::_owner` weak; smart pointers alone do not break the cycle.
- `metal-resize.patch` is AvaloniaUI/Avalonia#22215 rebased onto the referenced tag. Without it a
  Metal window resized while the render thread is mid-frame keeps drawing into a drawable of the
  old size, which macOS stretches over the new bounds until the next resize
  (AvaloniaUI/Avalonia#22424). A tiling window manager such as AeroSpace resizes every window as it
  opens, so there it hits the main window and Settings on most launches. Drop it once a release the
  app moves to carries AvaloniaUI/Avalonia#22998, the upstream fix, which also changes the managed
  side and so cannot ship as a patch here.

When no patch is left, delete this directory and everything that ships or checks the library:
`PatchedAvaloniaNative` and its use in `MacDesktopHost`, `PatchedAvaloniaNativeTests`, the macOS copy
entries in `Capacitor.App.csproj`, the bundle check in `desktop.yml` and the rebuild note on the
Avalonia group in `dependabot.yml`.

Rebuild after every Avalonia version bump or patch change: `./build.sh`, then commit the new
binary and the version stamp beside it, which `PatchedAvaloniaNativeTests` holds to the
Avalonia.Native assembly the app loads. The script clones the tag, applies the patches, generates
the MicroCom header and runs `xcodebuild`; the resulting file is universal (arm64 and x86_64) and
is signed with the rest of the bundle at release.
