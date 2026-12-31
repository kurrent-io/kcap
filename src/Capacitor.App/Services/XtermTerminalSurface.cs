namespace Capacitor.App.Services;

using SvcSystems.UI.Terminal;

/// Production ITerminalSurface wrapping SvcSystems.UI.Terminal's TerminalControlModel.
///
/// The model's UserInput carries both the viewer's input and the engine's replies (such as a cursor
/// position report), and a PTY round trip needs both. Only the first is typing, and a replay sends
/// neither. Subscribing to the engine's DataReceived as well would send every reply twice.
public sealed class XtermTerminalSurface : ITerminalSurface {
    /// The VM-owned model handle the view binds.
    public TerminalControlModel Model { get; }

    public event Action<byte[]>? InputProduced;
    public event Action? Typed;
    public event Action<int, int>? Resized;

    // The model exposes no Cols/Rows of its own; the wrapper's track every resize.
    public (int Cols, int Rows) CurrentSize => (Model.Terminal.Cols, Model.Terminal.Rows);

    // Either signal counts: the model's size event, or a size other than the placeholder.
    public bool Measured => _measured || CurrentSize != _placeholder;

    bool _measured;
    readonly (int Cols, int Rows) _placeholder;
    readonly string? _dumpPath;
    readonly string? _eventsPath;
    bool _feeding;
    bool _replaying;

    /// A local agent's pane. ConPTY leaves a resize's rewrapping to the terminal, so on Windows the
    /// emulator reflows; elsewhere the agent redraws on SIGWINCH, and a reflow under that redraw
    /// duplicates rows.
    public static XtermTerminalSurface ForLocalPane(string? dumpPath) =>
        new(80, 24, dumpPath, reflowOnResize: OperatingSystem.IsWindows(), awaitsPaneSize: true);

    /// <paramref name="dumpPath"/>: a file every fed frame is appended to as received, before
    /// any rewriting — the only record of what the emulator was given. Sizes and attach
    /// snapshots go to a sibling <c>.events</c> file, each stamped with the dump's byte length
    /// at that moment.
    /// <paramref name="awaitsPaneSize"/>: <paramref name="cols"/> × <paramref name="rows"/> is a
    /// placeholder, and <see cref="Measured"/> stays false until the pane first sizes the model.
    public XtermTerminalSurface(int cols, int rows, string? dumpPath = null, bool reflowOnResize = false, bool awaitsPaneSize = false) {
        _dumpPath = dumpPath;
        _eventsPath = dumpPath is null ? null : dumpPath + ".events";
        _measured = !awaitsPaneSize;
        _placeholder = (cols, rows);
        Model = new TerminalControlModel(new TerminalOptions {
            Cols = cols,
            Rows = rows,
            ReflowOnResize = reflowOnResize,
            // Advertising it switches an agent to key encodings no vendor's composer has been
            // checked with in this pane.
            KittyKeyboardEnabled = false,
        });

        Model.UserInput += OnUserInput;
        Model.SizeChanged += OnSizeChanged;
        NoteDiagnostic($"surface {cols}x{rows} reflow={reflowOnResize} placeholder={awaitsPaneSize}");
    }

    /// Characters parsed per call: each piece's rewritten copy stays under the 85 KB large-object threshold.
    const int ParseChars = 32 * 1024;

    public void Feed(string text, bool replay = false) => Feed([text], replay);

    /// The body of the model's own Feed, minus its UTF-8 encode and decode of the whole text: on a
    /// reattach's megabytes of ring those two copies land on the large-object heap.
    public void Feed(IReadOnlyList<string> pieces, bool replay = false) {
        Model.SearchService?.Invalidate();
        var atBottom = Model.Terminal.Buffer.IsAtBottom;
        var previous = (_feeding, _replaying);
        (_feeding, _replaying) = (true, replay);
        try {
            foreach (var piece in pieces) {
                if (_dumpPath is not null) File.AppendAllText(_dumpPath, piece);
                for (var start = 0; start < piece.Length; start += ParseChars)
                    Model.Terminal.Feed(TerminalGlyphSubstitution.Apply(piece, start, Math.Min(ParseChars, piece.Length - start)));
            }
        } finally {
            (_feeding, _replaying) = previous;
        }
        Model.UpdateDisplay();
        if (atBottom) Model.EnsureCaretIsVisible();
    }

    public void NoteDiagnostic(string line) {
        if (_eventsPath is null) return;
        try {
            var offset = File.Exists(_dumpPath) ? new FileInfo(_dumpPath!).Length : 0;
            File.AppendAllText(_eventsPath, $"{TimeProvider.System.GetUtcNow():O}\t@{offset}\t{line}\n");
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // Diagnostic only: an unwritable sidecar must not take the pane down.
        }
    }

    void OnUserInput(object? sender, TerminalUserInputEventArgs e) {
        if (_replaying) return;
        var data = e.Data.ToArray();
        if (!_feeding && !IsResizeReport(data)) Typed?.Invoke();
        InputProduced?.Invoke(data);
    }

    /// The in-band resize report (CSI 48 ; … t), the one reply the engine sends outside a feed.
    static bool IsResizeReport(ReadOnlySpan<byte> data) => data.StartsWith("\e[48;"u8) && data[^1] == (byte)'t';

    void OnSizeChanged(object? sender, TerminalSizeChangedEventArgs e) {
        _measured = true;
        NoteDiagnostic($"emulator {e.Cols}x{e.Rows}");
        Resized?.Invoke(e.Cols, e.Rows);
    }

    public void Resize(int cols, int rows) => Model.Terminal.Resize(cols, rows);
}
