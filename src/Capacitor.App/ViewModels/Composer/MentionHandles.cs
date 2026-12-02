namespace Capacitor.App.ViewModels.Composer;

public static class MentionHandles {
    /// <paramref name="display"/> without whitespace: one token a typed "@" can be matched against whole.
    public static string Of(string display) => string.Concat(display.Where(c => !char.IsWhiteSpace(c)));
}
