using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

[ParallelLimiter<SubprocessLimit>]
[RunOn(OS.Linux | OS.MacOs)]
public class CliModelListProbeTests {
    [TempDir] public required TempDir Tmp { get; init; }

    sealed class LineList(params string[] arguments) : ICliModelList {
        public IReadOnlyList<string> Arguments { get; } = arguments;
        public IReadOnlyList<string> UnsetVariables { get; init; } = [];
        public IReadOnlyList<string> FingerprintPaths => [];
        public string? Seen { get; private set; }

        public IReadOnlyList<VendorModelOption>? Parse(string stdout) {
            Seen = stdout;
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? null : [.. lines.Select(l => new VendorModelOption(l, l))];
        }
    }

    Task<IReadOnlyList<VendorModelOption>?> Run(string script, ICliModelList list, TimeSpan? deadline = null, CancellationToken ct = default) =>
        CliModelListProbe.RunAsync(
            "test", Tmp.CreateExecutable("vendor", "#!/bin/sh\n" + script), list, Tmp.PathTo("work"),
            BinaryProbe.FromEnvironment(), TimeProvider.System, NullLogger.Instance, ct, deadline);

    [Test]
    public async Task The_command_output_is_parsed_into_the_vendors_options() {
        var models = await Run("echo alpha; echo beta", new LineList("models"));

        await Assert.That(models!.Select(m => m.Value).SequenceEqual(["alpha", "beta"])).IsTrue();
    }

    [Test]
    public async Task The_command_receives_the_lists_arguments() {
        var models = await Run("""echo "$1"; echo "$2" """, new LineList("models", "--standalone"));

        await Assert.That(models!.Select(m => m.Value).SequenceEqual(["models", "--standalone"])).IsTrue();
    }

    /// <summary>The variable is set in this process, so its absence in the child proves the removal.</summary>
    [Test]
    [NotInParallel]
    public async Task A_variable_the_list_unsets_does_not_reach_the_command() {
        using var _ = EnvScope.Exclusive("KCAP_TEST_MODEL_LIST_AUTH", "1");

        var models = await Run("""echo "auth:${KCAP_TEST_MODEL_LIST_AUTH:-unset}" """,
            new LineList { UnsetVariables = ["KCAP_TEST_MODEL_LIST_AUTH"] });

        await Assert.That(models!.Single().Value).IsEqualTo("auth:unset");
    }

    [Test]
    public async Task Colour_codes_are_stripped_before_parsing() {
        var list = new LineList();

        await Run("""printf '\033[36mcomposer-2.5\033[39m\n'""", list);

        await Assert.That(list.Seen!.Trim()).IsEqualTo("composer-2.5");
    }

    [Test]
    public async Task The_command_runs_in_the_given_directory() {
        var models = await Run("pwd", new LineList());

        await Assert.That(Path.GetFileName(models!.Single().Value)).IsEqualTo("work");
    }

    /// <summary>A CLI that is signed out prints its own error, often to stdout; a non-zero exit says the
    /// output is not a list whatever it looks like.</summary>
    [Test]
    public async Task A_failing_command_answers_no_list() {
        var models = await Run("echo 'Error: Authentication required'; exit 1", new LineList());

        await Assert.That(models).IsNull();
    }

    [Test]
    public async Task A_command_that_overruns_its_deadline_answers_no_list() {
        var models = await Run("echo partial; sleep 30", new LineList(), deadline: TimeSpan.FromMilliseconds(300))
            .WaitAsync(TimeSpan.FromSeconds(20));

        await Assert.That(models).IsNull();
    }

    [Test]
    public async Task A_command_waiting_on_input_gets_end_of_file() {
        var models = await Run("read line; echo \"got:${line}\"", new LineList()).WaitAsync(TimeSpan.FromSeconds(20));

        await Assert.That(models!.Single().Value).IsEqualTo("got:");
    }

    [Test]
    public async Task A_missing_binary_answers_no_list() {
        var models = await CliModelListProbe.RunAsync(
            "test", Tmp.PathTo("absent"), new LineList(), Tmp.PathTo("work"),
            BinaryProbe.FromEnvironment(), TimeProvider.System, NullLogger.Instance, CancellationToken.None);

        await Assert.That(models).IsNull();
    }

    [Test]
    public async Task Cancellation_propagates() {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.That(async () => await Run("sleep 30", new LineList(), ct: cts.Token).WaitAsync(TimeSpan.FromSeconds(20)))
            .Throws<OperationCanceledException>();
    }
}
