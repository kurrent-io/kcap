using System.Reactive.Linq;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Composer;

/// Rows are <see cref="CommandRow"/>s, <see cref="FileMention"/>s or a lone <see cref="CommandsUnlisted"/>. Contexts must arrive on the UI thread.
public sealed class ComposerPicker : ReactiveObject, IDisposable {
    readonly CommandCompletion _commands;
    readonly MentionCompletion _mention;
    readonly IDisposable _contexts;
    ComposerContext? _context;
    int _generation;

    public ComposerPicker(IObservable<ComposerContext?> contexts, CommandCompletion commands, MentionCompletion mention) {
        _commands = commands;
        _mention = mention;
        _contexts = contexts.DistinctUntilChanged().Subscribe(Enter);
    }

    public IReadOnlyList<object> Rows {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = [];

    /// The command listing starts here rather than on the first "/", since a probe starts the harness.
    void Enter(ComposerContext? context) {
        _context = context;
        _commands.Reset();
        _mention.Reset();
        if (context is not null) _commands.Prefetch(context);
        Dismiss();
    }

    public async Task UpdateAsync(string text, int caret) {
        var generation = ++_generation;
        caret = Math.Clamp(caret, 0, text.Length);
        IReadOnlyList<object> rows = [];
        if (_context is { } at) {
            var commands = await _commands.RowsAsync(text, at);
            var files = await _mention.RowsAsync(text, caret, at);
            rows = commands ?? files ?? [];
        }
        if (generation == _generation) Rows = rows;
    }

    public void Dismiss() {
        _generation++;
        Rows = [];
    }

    public static (string Text, int Caret) Insert(object row, string text, int caret) => row switch {
        CommandRow command => CommandCompletion.Insert(command),
        CommandsUnlisted => (text, caret),
        FileMention file => MentionCompletion.Insert(file, text, Math.Clamp(caret, 0, text.Length)),
        _ => throw new ArgumentException($"not a picker row: {row.GetType().Name}", nameof(row)),
    };

    public void Dispose() => _contexts.Dispose();
}
