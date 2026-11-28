using System.Globalization;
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
        int _argumentCalls;
        public int ArgumentCalls => Volatile.Read(ref _argumentCalls);

        public IReadOnlyList<string> ArgumentsFor(string cliPath) {
            Interlocked.Increment(ref _argumentCalls);
            return arguments;
        }
        public Action<IDictionary<string, string?>, string> Prepare { get; init; } = (_, _) => { };
        public IReadOnlyList<string> FingerprintPaths => [];

        public void PrepareEnvironment(IDictionary<string, string?> environment, string workingDirectory) => Prepare(environment, workingDirectory);
        public string? Seen { get; private set; }

        public IReadOnlyList<VendorModelOption>? Parse(string stdout) {
            Seen = stdout;
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? null : [.. lines.Select(l => new VendorModelOption(l, l))];
        }
    }

    Task<IReadOnlyList<VendorModelOption>?> Run(string script, ICliModelList list, TimeSpan? deadline = null, CancellationToken ct = default) {
        var cli = Tmp.CreateExecutable("vendor", "#!/bin/sh\n" + script);
        return Probe(() => cli, list, deadline, ct: ct);
    }

    Task<IReadOnlyList<VendorModelOption>?> Probe(
            Func<string?> resolveCli, ICliModelList list, TimeSpan? deadline = null, Action? retry = null,
            CancellationToken ct = default) =>
        CliModelListProbe.RunAsync(
            "test", resolveCli, list, Tmp.PathTo("work"),
            BinaryProbe.FromEnvironment(), TimeProvider.System, NullLogger.Instance, ct, deadline, retry);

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

    [Test]
    public async Task The_lists_environment_reaches_the_command() {
        string? seenDirectory = null;
        var models = await Run("""echo "pure:${KCAP_TEST_MODEL_LIST_PURE:-unset}" """,
            new LineList { Prepare = (env, dir) => { env["KCAP_TEST_MODEL_LIST_PURE"] = "1"; seenDirectory = dir; } });

        await Assert.That(models!.Single().Value).IsEqualTo("pure:1");
        await Assert.That(seenDirectory).IsEqualTo(Tmp.PathTo("work"));
    }

    /// <summary>A descendant that keeps the output open after the command exits is killed with the run, so
    /// the probe answers within its deadline rather than when the descendant decides to exit.</summary>
    [Test]
    public async Task A_descendant_holding_the_output_is_ended_with_the_probe() {
        var pidFile = Tmp.PathTo("descendant.pid");
        var probe   = Run($"sleep 30 & echo $! > '{pidFile}'; sleep 1; echo model", new LineList(), deadline: TimeSpan.FromSeconds(3));

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!File.Exists(pidFile) || new FileInfo(pidFile).Length == 0) {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("the script never wrote its descendant's pid");
            await Task.Delay(20);
        }
        var pid      = int.Parse(File.ReadAllText(pidFile).Trim(), CultureInfo.InvariantCulture);
        var identity = PidIdentity.Capture(pid);

        await probe.WaitAsync(TimeSpan.FromSeconds(20));

        await PidIdentity.WaitUntilGoneAsync(pid, identity, TimeSpan.FromSeconds(10));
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
        await Assert.That(await Probe(() => Tmp.PathTo("absent"), new LineList())).IsNull();
        await Assert.That(await Probe(() => null, new LineList())).IsNull();
    }

    /// <summary>A partial list would hide models the vendor offers, so an oversized output publishes none.</summary>
    [Test]
    public async Task Output_past_the_cap_answers_no_list() {
        var models = await Run("yes composer-2.5 | head -n 100000", new LineList()).WaitAsync(TimeSpan.FromSeconds(20));

        await Assert.That(models).IsNull();
    }

    /// <summary>A catalog refresh has no outer bound, so a lookup that stalls must still end at the deadline.</summary>
    [Test]
    public async Task A_stalled_binary_lookup_answers_no_list_within_the_deadline() {
        using var stall = new ManualResetEventSlim();
        var started = Environment.TickCount64;

        try {
            var models = await Probe(() => { stall.Wait(TimeSpan.FromSeconds(30)); return null; }, new LineList(),
                deadline: TimeSpan.FromMilliseconds(300)).WaitAsync(TimeSpan.FromSeconds(25));

            await Assert.That(models).IsNull();
            await Assert.That(Environment.TickCount64 - started).IsLessThan(15_000);
        } finally {
            stall.Set();
        }
    }

    /// <summary>For OpenCode the arguments come from a version probe, a process of its own.</summary>
    [Test]
    public async Task A_lookup_that_returns_after_the_deadline_starts_nothing() {
        var cli  = Tmp.CreateExecutable("vendor", "#!/bin/sh\necho model\n");
        var list = new LineList();
        using var late = new ManualResetEventSlim();

        var models = await Probe(() => { Thread.Sleep(TimeSpan.FromSeconds(1)); late.Set(); return cli; }, list,
            deadline: TimeSpan.FromMilliseconds(200)).WaitAsync(TimeSpan.FromSeconds(20));
        late.Wait(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        await Assert.That(models).IsNull();
        await Assert.That(list.ArgumentCalls).IsEqualTo(0);
    }

    /// <summary>The probe it turned away was asked for by a change on disk, so the stuck one asks for
    /// another refresh when it ends rather than leaving that change unprobed.</summary>
    [Test]
    public async Task A_stuck_probe_holds_its_directory_and_asks_for_a_retry_when_it_ends() {
        var cli     = Tmp.CreateExecutable("vendor", "#!/bin/sh\necho model\n");
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stall = new ManualResetEventSlim();
        var lookups = 0;

        try {
            await Probe(() => { Interlocked.Increment(ref lookups); stall.Wait(TimeSpan.FromSeconds(30)); return cli; }, new LineList(),
                deadline: TimeSpan.FromMilliseconds(200), retry: () => retried.TrySetResult()).WaitAsync(TimeSpan.FromSeconds(20));

            var second = await Probe(() => { Interlocked.Increment(ref lookups); return cli; }, new LineList());

            await Assert.That(second).IsNull();
            await Assert.That(Volatile.Read(ref lookups)).IsEqualTo(1);
            await Assert.That(retried.Task.IsCompleted).IsFalse();
        } finally {
            stall.Set();
        }

        await retried.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Assert.That((await Probe(() => cli, new LineList()))!.Single().Value).IsEqualTo("model");
    }

    [Test]
    public async Task A_probe_that_nobody_skipped_asks_for_no_retry() {
        var cli     = Tmp.CreateExecutable("vendor", "#!/bin/sh\necho model\n");
        var retries = 0;

        await Probe(() => cli, new LineList(), retry: () => Interlocked.Increment(ref retries));
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        await Assert.That(Volatile.Read(ref retries)).IsEqualTo(0);
    }

    [Test]
    public async Task An_already_cancelled_probe_neither_looks_up_nor_claims_its_directory() {
        var cli     = Tmp.CreateExecutable("vendor", "#!/bin/sh\necho model\n");
        var lookups = 0;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.That(async () => await Probe(() => { Interlocked.Increment(ref lookups); return cli; }, new LineList(), ct: cancelled.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(Volatile.Read(ref lookups)).IsEqualTo(0);
        await Assert.That((await Probe(() => cli, new LineList()))!.Single().Value).IsEqualTo("model");
    }

    [Test]
    public async Task Cancellation_propagates() {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.That(async () => await Run("sleep 30", new LineList(), ct: cts.Token).WaitAsync(TimeSpan.FromSeconds(20)))
            .Throws<OperationCanceledException>();
    }
}
