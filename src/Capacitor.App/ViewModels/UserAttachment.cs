using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// A file delivered with a prompt. PreviewPath is set only for an image with a file on this machine; one
/// still being fetched from the server gains it when the fetch lands, and a file never found stays a name.
public sealed class UserAttachment(string fileName, string? previewPath) : ReactiveObject {
    public string FileName { get; } = fileName;

    public string? PreviewPath { get; internal set => this.RaiseAndSetIfChanged(ref field, value); } = previewPath;

    public static UserAttachment From(string path, string? root) {
        var resolved = root is not null && ToolDetail.IsImageExtension(path) ? ToolDetail.ResolvePreviewPath(path, root) : null;
        // Either separator: a remote session's Windows path reaches a Mac or Linux app too.
        return new(path[(path.LastIndexOfAny(['/', '\\']) + 1)..], resolved);
    }
}
