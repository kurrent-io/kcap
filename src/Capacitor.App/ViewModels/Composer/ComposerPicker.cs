using System.Reactive.Linq;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Composer;

/// Rows are <see cref="CommandRow"/>s, <see cref="ParticipantMention"/>s, <see cref="InviteMention"/>s or
/// <see cref="FileMention"/>s, participants ahead of files. Contexts must arrive on the UI thread.
public sealed class ComposerPicker : ReactiveObject, IDisposable {
    readonly CommandCompletion _commands;
    readonly MentionCompletion _mention;
    readonly ParticipantCompletion? _participants;
    readonly Action<ParticipantMention, int, int>? _picked;
    readonly IDisposable _contexts;
    ComposerContext? _context;
    int _generation;

    /// <param name="picked">Told the participant picked and its token's start and length in the text.</param>
    public ComposerPicker(IObservable<ComposerContext?> contexts, CommandCompletion commands, MentionCompletion mention,
            ParticipantCompletion? participants = null, Action<ParticipantMention, int, int>? picked = null) {
        _commands = commands;
        _mention = mention;
        _participants = participants;
        _picked = picked;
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
        IReadOnlyList<object>? commands = null, files = null;
        if (_context is { } at) {
            commands = await _commands.RowsAsync(text, at);
            files = await _mention.RowsAsync(text, caret, at);
        }
        IReadOnlyList<object> rows = commands ?? (_participants?.Rows(text, caret) is { Count: > 0 } guests ? [.. guests, .. files ?? []] : files ?? []);
        if (generation == _generation) Rows = rows;
    }

    public void Dismiss() {
        _generation++;
        Rows = [];
    }

    public static (string Text, int Caret) Insert(object row, string text, int caret) => row switch {
        CommandRow command => CommandCompletion.Insert(command),
        FileMention file => MentionCompletion.Insert(file, text, Math.Clamp(caret, 0, text.Length)),
        ParticipantMention participant => ParticipantCompletion.Insert(participant, text, Math.Clamp(caret, 0, text.Length)),
        InviteMention invite => ParticipantCompletion.Insert(invite, text, Math.Clamp(caret, 0, text.Length)),
        _ => throw new ArgumentException($"not a picker row: {row.GetType().Name}", nameof(row)),
    };

    /// After <see cref="Insert"/> put <paramref name="row"/> in the text, with the caret it returned.
    public void Picked(object row, int caret) {
        if (row is InviteMention invite) _participants?.PickInvite(invite);
        if (row is not ParticipantMention participant || _picked is null) return;
        var (start, length) = ParticipantCompletion.TokenBefore(participant, caret);
        _picked(participant, start, length);
    }

    public void Dispose() => _contexts.Dispose();
}
