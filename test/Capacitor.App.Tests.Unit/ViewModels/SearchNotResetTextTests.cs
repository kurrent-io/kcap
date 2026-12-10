using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Setup.Intelligence;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// <summary>Each kind of failed search reset says what is known: a lookup failure names it without guessing a cause,
/// and a setting that moved but did not finish does not claim search still uses Cohere and points at saving it again,
/// the one retry that works with the choice unchanged</summary>
public class SearchNotResetTextTests {
    [Test]
    [Arguments(SearchResetFailure.NotMoved,     "could not be moved off Cohere", null)]
    [Arguments(SearchResetFailure.LookupFailed, "could not be looked up", "connection")]
    [Arguments(SearchResetFailure.Unfinished,   "Save the search setting again", "Cohere")]
    public async Task Each_failure_says_only_what_is_known(SearchResetFailure failure, string says, string? never) {
        var text = SearchNotResetText.For(failure);

        await Assert.That(text).Contains(says);
        if (never is not null) await Assert.That(text).DoesNotContain(never);
    }
}
