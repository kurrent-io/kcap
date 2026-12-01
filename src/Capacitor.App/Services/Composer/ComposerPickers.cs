using Capacitor.App.ViewModels.Composer;

namespace Capacitor.App.Services.Composer;

public sealed class ComposerPickers(FileCatalog files, CommandCatalog commands) {
    public ComposerPicker Create(IObservable<ComposerContext?> contexts, ParticipantCompletion? participants = null,
            Action<ParticipantMention, int, int>? picked = null) =>
        new(contexts, new CommandCompletion(commands.ListAsync, commands.SigilOf), new MentionCompletion(files.InRepoAsync, files.InFolderAsync),
            participants, picked);
}
