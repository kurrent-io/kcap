# Patched Avalonia.Native for macOS

`libAvaloniaNative.patched.dylib` is Avalonia's macOS native library, built from the tag the app
references with every `*.patch` here applied, and loaded in place of the package's copy through
`PatchedAvaloniaNative`.

- `metal-resize.patch` is AvaloniaUI/Avalonia#22215 rebased onto the referenced tag. Without it a
  Metal window resized while the render thread is mid-frame keeps drawing into a drawable of the
  old size, which macOS stretches over the new bounds until the next resize
  (AvaloniaUI/Avalonia#22424). A tiling window manager such as AeroSpace resizes every window as it
  opens, so there it hits the main window and Settings on most launches. The upstream fix is
  AvaloniaUI/Avalonia#22998, which also changes the managed side and so cannot ship as a patch
  here: once a release the app moves to carries it, delete this directory, `PatchedAvaloniaNative`
  and the bundle check in `desktop.yml`.

Rebuild after every Avalonia version bump or patch change: `./build.sh`, then commit the new
binary and the version stamp beside it, which `PatchedAvaloniaNativeTests` holds to the
Avalonia.Native assembly the app loads. The script clones the tag, applies the patches, generates
the MicroCom header and runs `xcodebuild`; the resulting file is universal (arm64 and x86_64) and
is signed with the rest of the bundle at release.
