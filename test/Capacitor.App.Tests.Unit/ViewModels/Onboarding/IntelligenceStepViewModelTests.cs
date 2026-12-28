using Capacitor.App.Tests.Unit.Services;
using Capacitor.App.ViewModels.Onboarding;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Setup.Intelligence;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels.Onboarding;

/// <summary>The local edition's background intelligence page: the local agents it offers are the ticked harnesses this
/// machine can run headless, Next posts the answer and holds on a refusal, and not now stores nothing</summary>
public class IntelligenceStepViewModelTests {
    sealed class Harness {
        public readonly FakeKcapCli Cli = new();
        public bool Local = true;
        public HarnessId[] Ticked = [HarnessId.Claude, HarnessId.Codex, HarnessId.Cursor];
        public string[] Headless = ["claude", "codex"];
        public readonly IntelligenceStepViewModel Vm;

        public Harness() =>
            Vm = new IntelligenceStepViewModel(Cli, action => action(), () => Local, () => Ticked, _ => Task.FromResult(Headless));

        public async Task EnterAsync() {
            await Vm.OnEnterAsync(CancellationToken.None);
            await Vm.Loading;
        }

        public IntelligenceOption Option(string token) => Vm.Options.Single(o => o.Token == token);
    }

    [Test]
    public async Task Offers_each_ticked_harness_the_machine_runs_headless_then_a_provider_and_not_now() {
        var h = new Harness { Ticked = [HarnessId.Codex, HarnessId.Cursor] };
        await h.EnterAsync();

        await Assert.That(h.Vm.Options.Select(o => o.Token))
            .IsEquivalentTo(["codex", IntelligenceOption.ProviderToken, IntelligenceAnswer.NoneToken], CollectionOrdering.Matching);
        await Assert.That(h.Option("codex").IsSelected).IsTrue();
    }

    /// Copilot and Cursor cannot run the server's headless prompts, so the page promises an agent only when it offers one.
    [Test]
    public async Task The_page_mentions_a_local_agent_only_when_it_offers_one() {
        var offered = new Harness();
        await offered.EnterAsync();
        await Assert.That(offered.Vm.Lede!).Contains("your own coding agent");

        var copilotOnly = new Harness { Ticked = [HarnessId.Copilot], Headless = [] };
        await copilotOnly.EnterAsync();
        await Assert.That(copilotOnly.Vm.Options.Any(o => o.IsLocalAgent)).IsFalse();
        await Assert.That(copilotOnly.Vm.Lede!).DoesNotContain("your own coding agent");
        await Assert.That(copilotOnly.Vm.Lede!).Contains("a provider with your API key");
        await Assert.That(copilotOnly.Vm.Lede!).Contains("Claude Code, Codex, Pi and OpenCode");
    }

    [Test]
    [Arguments("claude", "My local agent: Claude Code", "Runs on this machine through Claude Code's own sign-in and quota. Nothing goes anywhere it does not already send.")]
    [Arguments("codex", "My local agent: Codex", "Runs on this machine through Codex's own sign-in and quota. Nothing goes anywhere it does not already send.")]
    [Arguments("pi", "My local agent: Pi", "Runs on this machine through Pi's own sign-in or key. Nothing goes anywhere it does not already send.")]
    [Arguments("opencode", "My local agent: OpenCode", "Runs on this machine through OpenCode's own sign-in or key. Nothing goes anywhere it does not already send.")]
    public async Task A_local_agent_card_names_the_agent_and_where_its_access_comes_from(string token, string label, string detail) {
        var option = IntelligenceOption.LocalAgent(token);

        await Assert.That(option.Label).IsEqualTo(label);
        await Assert.That(option.Detail).IsEqualTo(detail);
    }

    /// The Harnesses page can change between visits; an agent unticked there must not be offered, or sent, here.
    [Test]
    public async Task Coming_back_after_the_ticks_change_offers_the_new_ticks_and_keeps_a_choice_still_offered() {
        var h = new Harness();
        await h.EnterAsync();
        h.Option(IntelligenceOption.ProviderToken).IsSelected = true;

        h.Ticked = [HarnessId.Codex];
        await h.EnterAsync();

        await Assert.That(h.Vm.Options.Select(o => o.Token))
            .IsEquivalentTo(["codex", IntelligenceOption.ProviderToken, IntelligenceAnswer.NoneToken], CollectionOrdering.Matching);
        await Assert.That(h.Option(IntelligenceOption.ProviderToken).IsSelected).IsTrue();
        await Assert.That(h.Vm.Options.Count(o => o.IsSelected)).IsEqualTo(1);
    }

    [Test]
    public async Task With_no_local_agent_to_offer_not_now_is_preselected() {
        var h = new Harness { Headless = [] };
        await h.EnterAsync();

        await Assert.That(h.Option(IntelligenceAnswer.NoneToken).IsSelected).IsTrue();
    }

    [Test]
    public async Task Off_the_local_path_the_page_passes_through_and_posts_nothing() {
        var h = new Harness { Local = false };

        await Assert.That(h.Vm.PassThrough).IsTrue();
        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None)).IsTrue();
        await Assert.That(h.Cli.IntelligenceCalls).IsEmpty();
    }

    [Test]
    public async Task Next_posts_the_local_agent_and_keeps_what_the_server_applied() {
        var h = new Harness();
        await h.EnterAsync();

        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None)).IsTrue();
        await Assert.That(h.Cli.IntelligenceCalls.Single().Answer.Harness).IsEqualTo("claude");
        await Assert.That(h.Cli.IntelligenceCalls.Single().ImportOutcomes).IsNull();
        await Assert.That(h.Vm.Applied!.ResolvesTitles).IsTrue();
    }

    /// <summary>An on-premises Cohere authenticates at its network boundary, so its endpoint alone lets the step go on, and
    /// the import answer that follows resends it</summary>
    [Test]
    public async Task Cohere_on_its_own_endpoint_goes_on_without_a_key() {
        var h = new Harness();
        await h.EnterAsync();
        h.Option(IntelligenceOption.ProviderToken).IsSelected = true;
        h.Vm.SelectedVendor = IntelligenceVendor.Cohere;

        await Assert.That(h.Vm.OffersBaseUrl).IsTrue();
        await Assert.That(h.Vm.CanContinue).IsFalse();
        h.Vm.BaseUrl = " https://cohere.internal ";
        await Assert.That(h.Vm.CanContinue).IsTrue();

        await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None);
        await h.Vm.ApplyImportOutcomesAsync(true, CancellationToken.None);

        await Assert.That(string.Join(",", h.Cli.IntelligenceCalls.Select(c => c.BaseUrl))).IsEqualTo("https://cohere.internal,https://cohere.internal");
        await Assert.That(h.Cli.IntelligenceCalls[0].Key).IsEqualTo("");
    }

    [Test]
    public async Task A_provider_needs_a_key_and_leaves_an_untouched_default_model_to_the_server() {
        var h = new Harness();
        await h.EnterAsync();
        h.Option(IntelligenceOption.ProviderToken).IsSelected = true;
        h.Vm.SelectedVendor = IntelligenceVendor.OpenAI;

        await Assert.That(h.Vm.Model).IsEqualTo(IntelligenceVendor.OpenAI.DefaultModel);
        await Assert.That(h.Vm.CanContinue).IsFalse();

        h.Vm.ApiKey = "sk-typed";
        await Assert.That(h.Vm.CanContinue).IsTrue();
        await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None);

        var call = h.Cli.IntelligenceCalls.Single();
        await Assert.That(call.Answer.Vendor).IsEqualTo(IntelligenceVendor.OpenAI);
        await Assert.That(call.Model).IsNull();
        await Assert.That(call.Key).IsEqualTo("sk-typed");
    }

    /// A key belongs to the provider it was typed for; sending it to another would hand it to that provider's probe.
    [Test]
    public async Task Changing_the_provider_clears_the_key() {
        var h = new Harness();
        await h.EnterAsync();
        h.Option(IntelligenceOption.ProviderToken).IsSelected = true;
        h.Vm.ApiKey = "sk-ant";

        h.Vm.SelectedVendor = IntelligenceVendor.OpenAI;

        await Assert.That(h.Vm.ApiKey).IsEmpty();
        await Assert.That(h.Vm.CanContinue).IsFalse();
    }

    [Test]
    public async Task An_edited_model_is_sent() {
        var h = new Harness();
        await h.EnterAsync();
        h.Option(IntelligenceOption.ProviderToken).IsSelected = true;
        h.Vm.Model  = " claude-haiku-4-5 ";
        h.Vm.ApiKey = "sk";

        await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None);

        await Assert.That(h.Cli.IntelligenceCalls.Single().Model).IsEqualTo("claude-haiku-4-5");
    }

    [Test]
    public async Task A_refusal_holds_the_page_with_the_servers_reason() {
        var h = new Harness();
        h.Cli.IntelligenceBehavior = _ => Task.FromResult<IntelligenceSetupOutcome>(new IntelligenceSetupOutcome.Refused("key_rejected: 401 invalid"));
        await h.EnterAsync();
        h.Option(IntelligenceOption.ProviderToken).IsSelected = true;
        h.Vm.ApiKey = "sk";

        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None)).IsFalse();
        await Assert.That(h.Vm.Error).IsEqualTo("The provider refused the key: 401 invalid");
        await Assert.That(h.Vm.Applied).IsNull();
    }

    [Test]
    public async Task An_unreachable_server_holds_the_page_too() {
        var h = new Harness();
        h.Cli.IntelligenceBehavior = _ => Task.FromResult<IntelligenceSetupOutcome>(new IntelligenceSetupOutcome.Failed("connection refused"));
        await h.EnterAsync();

        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None)).IsFalse();
        await Assert.That(h.Vm.Error).Contains("connection refused");
    }

    /// <summary>The answer is stored, so the page shows why search was not moved off Cohere once, then lets the wizard
    /// go on without sending it again</summary>
    [Test]
    public async Task A_saved_answer_that_left_search_on_cohere_says_why_then_goes_on() {
        var h = new Harness();
        h.Cli.IntelligenceBehavior = _ => Task.FromResult<IntelligenceSetupOutcome>(
            new IntelligenceSetupOutcome.Applied(new("local_agent", "claude", null, true, 200, ["titles"]), SearchResetFailure.NotMoved));
        await h.EnterAsync();

        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None)).IsFalse();
        await Assert.That(h.Vm.Error).IsEqualTo(Capacitor.App.ViewModels.SearchNotResetText.For(SearchResetFailure.NotMoved));
        await Assert.That(h.Vm.Applied).IsNotNull();

        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None)).IsTrue();
        await Assert.That(h.Cli.IntelligenceCalls.Count).IsEqualTo(1);
    }

    /// <summary>A note stands only for the answer stored last: coming back to it after another was stored sends it again</summary>
    [Test]
    public async Task An_answer_noted_before_another_was_stored_is_sent_again() {
        var h = new Harness();
        h.Cli.IntelligenceBehavior = answer => Task.FromResult<IntelligenceSetupOutcome>(
            new IntelligenceSetupOutcome.Applied(new("local_agent", answer.Harness, null, true, 200, ["titles"]), answer.Harness == "claude" ? SearchResetFailure.NotMoved : null));
        await h.EnterAsync();

        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None)).IsFalse();
        h.Option("codex").IsSelected = true;
        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None)).IsTrue();
        h.Option("claude").IsSelected = true;
        await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None);

        await Assert.That(h.Cli.IntelligenceCalls.Select(c => c.Answer.Harness ?? "")).IsEquivalentTo(["claude", "codex", "claude"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Not_now_and_skip_store_nothing() {
        var h = new Harness();
        await h.EnterAsync();
        h.Option(IntelligenceAnswer.NoneToken).IsSelected = true;

        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None)).IsTrue();
        await Assert.That(await h.Vm.CanLeaveAsync(WizardNavigation.Skip, CancellationToken.None)).IsTrue();
        await Assert.That(h.Cli.IntelligenceCalls).IsEmpty();
        await Assert.That(h.Vm.Applied).IsNull();
    }

    [Test]
    public async Task The_import_choice_re_posts_the_same_answer_with_it() {
        var h = new Harness();
        await h.EnterAsync();
        h.Option(IntelligenceOption.ProviderToken).IsSelected = true;
        h.Vm.SelectedVendor = IntelligenceVendor.Cohere;
        h.Vm.ApiKey = "co";
        await h.Vm.CanLeaveAsync(WizardNavigation.Next, CancellationToken.None);

        await h.Vm.ApplyImportOutcomesAsync(false, CancellationToken.None);

        await Assert.That(h.Cli.IntelligenceCalls[1]).IsEqualTo((IntelligenceAnswer.Provider(IntelligenceVendor.Cohere),
            (string?)null, (string?)"co", (bool?)false, (string?)null));
    }
}
