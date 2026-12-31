namespace Capacitor.Cli.Core;

/// <summary>Why kcap can't write where it keeps its data.</summary>
/// <param name="Kind">One of <see cref="StorageProblemKinds"/>. Another daemon version may report one this build does not know.</param>
/// <param name="Folder">The folder that refused the write.</param>
public sealed record StorageProblem(string Kind, string Folder) {
    /// <summary>What to tell the user: what is wrong, then what to do about it.</summary>
    public string Describe() => Kind switch {
        StorageProblemKinds.Full   => "Your disk is full, so kcap can't save its data. Free up some space.",
        StorageProblemKinds.Denied => $"kcap can't write to {Folder}. Check the folder's permissions.",
        _                          => $"kcap can't save its data in {Folder}.",
    };
}
