using System.Text.RegularExpressions;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Unit.Commands;

public partial class PassCommandTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    const string Url = "https://kcap.test";

    sealed record Run(int Exit, string Out, string Error);

    static async Task<Run> PassAsync(IPassesApi api, bool interactive, params string[] args) => await PassAsync(api, Url, interactive, args);

    static async Task<Run> PassAsync(IPassesApi api, string url, bool interactive, params string[] args) {
        var (output, error) = (new StringWriter(), new StringWriter());
        var exit = await new PassCommand(api, url).HandleAsync(["pass", .. args], new PassTerminal(output, error, interactive, () => "y"));

        return new(exit, output.ToString(), error.ToString());
    }

    /// <summary>The real client against <paramref name="stub"/>, a server that needs a login, with none stored.</summary>
    ServiceProvider RealClient(WireMockServer stub, TimeSpan? timeout = null) {
        Respond(stub, "/auth/config", 200, """{"provider":"GitHubApp"}""");
        var url      = stub.Urls[0];
        var profiles = Resolutions.At(url, Config.Root);
        var services = new ServiceCollection()
            .AddSingleton(Config.Root).AddSingleton(profiles).AddSingleton(new CapacitorServer(url, Config.Root, profiles))
            .AddCapacitorHttp(ProfileOverrides.None, MachineAuth.None);
        if (timeout is { } t) services.AddHttpClient(CapacitorClients.Default).ConfigureHttpClient(c => c.Timeout = t);

        return services.BuildServiceProvider();
    }

    static void Respond(WireMockServer stub, string path, int status, string body, TimeSpan? delay = null) {
        var response = Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body);
        stub.Given(Request.Create().WithPath(path)).RespondWith(delay is { } d ? response.WithDelay(d) : response);
    }

    /// <summary>With nobody at a terminal, a pass that needs sharing is left for approval in kcap, even though the
    /// reader would have answered yes.</summary>
    [Test]
    public async Task PassCommand_NoTty_DoesNotApprove() {
        var api = new FakePassesApi { SendResult = FakePassesApi.AwaitingApproval("You're sharing this session with Sam.") };

        var run = await PassAsync(api, interactive: false, "Sam", "--session", "s-1", "--brief", "Look at the retry loop");

        await Assert.That(api.Sent.Count).IsEqualTo(1);
        await Assert.That(api.Approved).IsEmpty();
        await Assert.That(api.Declined).IsEmpty();
        await Assert.That(run.Out).Contains($"Waiting for your approval in kcap: {Url}/passes?tab=sent");
        await Assert.That(run.Exit).IsEqualTo(0);
    }

    /// <summary>A sent pass names the recipient; one the server says has no chat DM also says they see it in kcap only.</summary>
    [Test]
    [Arguments(false, "Sent to Sam Jones.")]
    [Arguments(true, "Sent to Sam Jones. They haven't connected Slack or Teams, so they'll see this in kcap only.")]
    public async Task PassCommand_Sent_SaysWhetherTheRecipientSeesItInKcapOnly(bool kcapOnly, string says) {
        var api = new FakePassesApi { SendResult = new PassSendResult.Sent(new("p1", "sent", [], null, null, null, kcapOnly)) };

        var run = await PassAsync(api, interactive: false, "Sam", "--session", "s-1");

        await Assert.That(run.Out.TrimEnd()).IsEqualTo(says);
        await Assert.That(run.Exit).IsEqualTo(0);
    }

    /// <summary>A pass waiting for approval to a recipient with no chat DM says, before the question, that once approved
    /// they see it in kcap only.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PassCommand_AwaitingApproval_SaysWhetherTheRecipientSeesItInKcapOnly(bool kcapOnly) {
        var api = new FakePassesApi {
            SendResult = new PassSendResult.AwaitingApproval(new("p1", "awaiting_approval", [], "You're sharing this session with Sam.", null, null, kcapOnly))
        };

        var run = await PassAsync(api, interactive: true, "Sam", "--session", "s-1");

        const string line = "Once approved, Sam Jones will see it in kcap only, since they haven't connected Slack or Teams.";
        if (kcapOnly) {
            await Assert.That(run.Error).Contains(line);
            await Assert.That(run.Error.IndexOf(line, StringComparison.Ordinal)).IsLessThan(run.Error.IndexOf("Share and send?", StringComparison.Ordinal));
        } else {
            await Assert.That(run.Error).DoesNotContain("kcap only");
        }

        await Assert.That(api.Approved.Count).IsEqualTo(1);
    }

    /// <summary>A send the server fails ends with its message and exit 1, not a crash report, and says the pass may have
    /// been sent: the server may have stored it, and a second send would duplicate it.</summary>
    [Test]
    public async Task PassCommand_SendFails_PrintsServerMessage() {
        var api = new FakePassesApi { SendFails = new CapacitorApiException(500, "Server error") };

        var run = await PassAsync(api, interactive: true, "Sam", "--session", "s-1");

        await Assert.That(run.Error).Contains("Server error");
        await Assert.That(run.Error).Contains($"The pass may have been sent. Check {Url}/passes?tab=sent before passing it again.");
        await Assert.That(run.Exit).IsEqualTo(1);
    }

    /// <summary>A failed approve call may still have landed, or left the pass waiting: the user is told so and where to
    /// check it.</summary>
    [Test]
    public async Task PassCommand_ApprovalFails_SaysPassMayStillAwaitApproval() {
        var api = new FakePassesApi {
            SendResult  = FakePassesApi.AwaitingApproval("You're sharing this session with Sam."),
            AnswerFails = new CapacitorApiException(null, "Cannot reach the server")
        };

        var run = await PassAsync(api, interactive: true, "Sam", "--session", "s-1");

        await Assert.That(api.Approved.Count).IsEqualTo(1);
        await Assert.That(run.Error).Contains("Cannot reach the server");
        await Assert.That(run.Error).Contains($"may still be waiting for approval: {Url}/passes?tab=sent");
        await Assert.That(run.Exit).IsEqualTo(1);
    }

    /// <summary>While the server does not offer passes, or cannot say whether it does (refused login, server error,
    /// unreachable), the command's whole answer is the unknown-command answer, and it asks the server nothing more.</summary>
    [Test]
    [Arguments("not offered")]
    [Arguments("login refused")]
    [Arguments("server error")]
    [Arguments("unreachable")]
    public async Task PassCommand_SurfacesFalse_OutputEqualsUnknownCommand(string surfaces) {
        var api = surfaces switch {
            "not offered"   => new FakePassesApi { Offered = false },
            "login refused" => new FakePassesApi { OfferedFails = new CapacitorApiException(401, "Not logged in") },
            "server error"  => new FakePassesApi { OfferedFails = new CapacitorApiException(500, "Server error") },
            _               => new FakePassesApi { OfferedFails = new CapacitorApiException(null, "Cannot reach the server") }
        };
        var unknown = new StringWriter();
        var unknownExit = UnknownCommand.Write(unknown, "pass");

        var run = await PassAsync(api, interactive: true, "Sam", "--session", "s-1");

        await Assert.That(run.Error).IsEqualTo(unknown.ToString());
        await Assert.That(run.Error).IsEqualTo($"Unknown command: pass{Environment.NewLine}");
        await Assert.That(run.Out).IsEmpty();
        await Assert.That(run.Exit).IsEqualTo(unknownExit);
        await Assert.That(api.Sent).IsEmpty();
    }

    /// <summary>With no login, the real client's surfaces read is refused, and the command still prints only the
    /// unknown-command answer: no re-auth hint reaches stderr ahead of it.</summary>
    [Test, NotInParallel]
    public async Task PassCommand_NoLogin_RealClient_PrintsOnlyUnknownCommand() {
        using var stub = WireMockServer.Start();
        Respond(stub, "/api/users/me/surfaces", 401, """{"error":"Not logged in"}""");
        await using var sp = RealClient(stub);

        using var console = ConsoleOutput.StartErrorCapture();
        var run = await PassAsync(sp.GetRequiredService<IPassesApi>(), stub.Urls[0], interactive: true, "Sam", "--session", "s-1");

        await Assert.That(stub.LogEntries.Count(e => e.RequestMessage.Path == "/api/users/me/surfaces")).IsGreaterThanOrEqualTo(1);
        await Assert.That(console.GetCapturedError()).IsEmpty();
        await Assert.That(run.Error).IsEqualTo($"Unknown command: pass{Environment.NewLine}");
        await Assert.That(run.Out).IsEmpty();
    }

    /// <summary>The client's timeout on the send or on the approval may follow a write the server made, so it ends like
    /// any failed call there: a message saying where to check and exit 1, not a crash report.</summary>
    [Test]
    [Arguments("send", "The pass may have been sent.")]
    [Arguments("approve", "the pass may still be waiting for approval")]
    public async Task PassCommand_CallTimesOut_SaysCheckSentLink(string call, string check) {
        using var stub = WireMockServer.Start();
        Respond(stub, "/api/users/me/surfaces", 200, """{"passes":true}""");
        Respond(stub, "/api/users/search", 200, """{"candidates":[{"id":"github:2","display_name":"Sam Jones"}]}""");
        var slow = TimeSpan.FromSeconds(10);
        if (call == "send") {
            Respond(stub, "/api/passes", 202, "{}", slow);
        } else {
            Respond(stub, "/api/passes", 202, """{"pass_id":"p1","state":"awaiting_approval","grants":[],"approval_text":"Share it?"}""");
            Respond(stub, "/api/passes/p1/approve", 200, "{}", slow);
        }
        await using var sp = RealClient(stub, TimeSpan.FromMilliseconds(500));

        var run = await PassAsync(sp.GetRequiredService<IPassesApi>(), stub.Urls[0], interactive: true, "Sam", "--session", "s-1");

        await Assert.That(run.Error).Contains("did not answer in time");
        await Assert.That(run.Error).Contains(check);
        await Assert.That(run.Error).Contains($"{stub.Urls[0]}/passes?tab=sent");
        await Assert.That(run.Exit).IsEqualTo(1);
    }

    /// <summary>Neither command appears in the command list, and neither has a help page.</summary>
    [Test]
    public async Task PassCommand_OmittedFromHelp() {
        var usage = EmbeddedResources.Load("help-usage.txt");

        await Assert.That(PassOrMessageLine().IsMatch(usage)).IsFalse();
        await Assert.That(EmbeddedResources.TryLoad("help-pass.txt")).IsNull();
        await Assert.That(EmbeddedResources.TryLoad("help-message.txt")).IsNull();
    }

    [GeneratedRegex(@"(?m)^\s+(pass|message)\b")]
    private static partial Regex PassOrMessageLine();
}
