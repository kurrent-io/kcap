using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Files;

namespace Capacitor.App.Services.Composer;

public sealed class FileCatalog(IProcessRunner runner, UserHome home, CancellationToken shutdown) {
    readonly FileSearch _search = new(runner, home);

    public Task<IReadOnlyList<string>> InRepoAsync(string directory) => Task.Run(() => _search.ListRepoAsync(directory, shutdown));

    public Task<IReadOnlyList<string>> InFolderAsync(string directory, string folder) => Task.Run(() => _search.ListFolder(directory, folder));
}
