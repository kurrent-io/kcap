using System.Text.Json;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

public class LanguageServerStartupTests {
    const string Version = "1.2.3";

    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    static JsonElement Json(string json) => JsonElement.Parse(json);

    static string Catalog(bool any) =>
        any ? """{"clientModelConfigs":[{"label":"Gemini","modelOrAlias":{"model":"M1"}}]}""" : "{}";

    static string Mcp(params string[] names) =>
        "{\"states\":[" + string.Join(",", names.Select(n => $"{{\"spec\":{{\"serverName\":\"{n}\"}},\"tools\":[{{}}]}}")) + "]}";

    sealed class FakeProcess : ILanguageServerProcess {
        public int     Pid       => 7;
        public bool    HasExited { get; set; }
        public int?    ExitCode  { get; set; }
        public string  Log       { get; set; } = "";
        public string  LogTail(int maxBytes) => Log;
        public Task    TerminateAsync(TimeSpan? timeout = null) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class FakeClient(Func<string, FakeClient, JsonElement> reply) : ILanguageServerClient {
        public List<string> Calls { get; } = [];

        /// <summary>Honours its token as a real HTTP call does: a call started with an expired bound fails at once.</summary>
        public Task<JsonElement> CallAsync(string method, JsonElement body, CancellationToken ct) {
            if (ct.IsCancellationRequested) return Task.FromCanceled<JsonElement>(ct);

            Calls.Add(method);

            return Task.FromResult(reply(method, this));
        }

        public IAsyncEnumerable<JsonElement> StreamAsync(string method, JsonElement body, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>Answers like a healthy engine except that <paramref name="hangOn"/> never answers until its token is cancelled.</summary>
    sealed class HangingClient(string hangOn) : ILanguageServerClient {
        readonly FakeClient _healthy = Healthy();

        public async Task<JsonElement> CallAsync(string method, JsonElement body, CancellationToken ct) {
            if (method == hangOn) await Task.Delay(Timeout.Infinite, ct);

            return await _healthy.CallAsync(method, body, ct);
        }

        public IAsyncEnumerable<JsonElement> StreamAsync(string method, JsonElement body, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    // A call the deadline cancels finishes on the thread pool, which the Task.Yield() steps can outrun on a busy
    // runner, so once the clock is past every deadline the task gets real time to settle.
    static async Task Drive(FakeTimeProvider time, Task task) {
        for (var i = 0; i < 2000 && !task.IsCompleted; i++) {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
        }

        // The caller asserts the outcome; only settling matters here.
        try { await task.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
    }

    static async Task<AppEngineLaunchException> Failure(Task task, FakeTimeProvider time) {
        await Drive(time, task);
        await Assert.That(task.IsCompleted).IsTrue();

        return (await Assert.ThrowsAsync<AppEngineLaunchException>(async () => await task))!;
    }

    static FakeClient Healthy(bool auth = true, bool catalog = true, string[]? mcp = null) =>
        new((m, _) => m switch {
            "GetAuthStatus"             => Json(auth ? """{"authResult":{"hasValidAuth":true}}""" : """{"authResult":{}}"""),
            "GetCascadeModelConfigData" => Json(Catalog(catalog)),
            "GetMcpServerStates"        => Json(Mcp(mcp ?? [])),
            _                           => Json("{}")
        });

    [Test]
    public async Task Waits_for_catalog_then_settles_three_seconds() {
        var time   = new FakeTimeProvider();
        var client = Healthy();
        var task   = LanguageServerStartup.WaitReadyAsync(new FakeProcess(), Version, client, [], time, Deadline, CancellationToken.None);

        for (var i = 0; i < 3; i++) await Task.Yield();
        time.Advance(TimeSpan.FromMilliseconds(2900));
        await Task.Yield();
        await Assert.That(task.IsCompleted).IsFalse();

        await Drive(time, task);
        await task;
    }

    [Test]
    public async Task No_auth_throws_auth_unavailable() {
        var time = new FakeTimeProvider();
        var ex   = await Failure(
            LanguageServerStartup.WaitReadyAsync(new FakeProcess { Log = "tail" }, Version, Healthy(auth: false), [], time, Deadline, CancellationToken.None),
            time
        );

        await Assert.That(ex.Code).IsEqualTo("antigravity_app_engine_auth_unavailable");
        await Assert.That(ex.Details).Contains("App version: 1.2.3").And.Contains("method=GetAuthStatus").And.Contains("tail");
    }

    [Test]
    public async Task Process_exit_throws_exited_with_log_tail() {
        var time   = new FakeTimeProvider();
        var proc   = new FakeProcess { HasExited = true, ExitCode = 3, Log = "bind: address in use" };
        var client = new FakeClient((_, _) => throw new HttpRequestException("refused"));
        var ex     = await Failure(LanguageServerStartup.WaitReadyAsync(proc, Version, client, [], time, Deadline, CancellationToken.None), time);

        await Assert.That(ex.Code).IsEqualTo("antigravity_app_engine_exited");
        await Assert.That(ex.Details).Contains("3").And.Contains("bind: address in use");
    }

    [Test]
    public async Task Connection_refused_while_process_lives_is_not_up_yet() {
        var time  = new FakeTimeProvider();
        var calls = 0;
        var inner = Healthy();
        var client = new FakeClient((m, c) => {
            if (m == "GetStatus" && ++calls < 4) throw new HttpRequestException("refused");

            return inner.CallAsync(m, Json("{}"), CancellationToken.None).GetAwaiter().GetResult();
        });
        var task = LanguageServerStartup.WaitReadyAsync(new FakeProcess(), Version, client, [], time, Deadline, CancellationToken.None);

        await Drive(time, task);
        await task;
        await Assert.That(calls).IsEqualTo(4);
    }

    [Test]
    public async Task Rpc_404_throws_unsupported_with_method_and_body() {
        var time   = new FakeTimeProvider();
        var client = new FakeClient((m, _) => throw new LanguageServerRpcException(m, 404, "no such method"));
        var ex     = await Failure(
            LanguageServerStartup.WaitReadyAsync(new FakeProcess { Log = "tail" }, Version, client, [], time, Deadline, CancellationToken.None),
            time
        );

        await Assert.That(ex.Code).IsEqualTo("antigravity_app_engine_unsupported");
        await Assert.That(ex.Details).Contains("GetStatus").And.Contains("404").And.Contains("no such method").And.Contains("tail").And.Contains("App version: 1.2.3");
    }

    [Test]
    public async Task Empty_catalog_at_deadline_is_unsupported() {
        var time = new FakeTimeProvider();
        var ex   = await Failure(
            LanguageServerStartup.WaitReadyAsync(new FakeProcess(), Version, Healthy(catalog: false), [], time, TimeSpan.FromSeconds(10), CancellationToken.None),
            time
        );

        await Assert.That(ex.Code).IsEqualTo("antigravity_app_engine_unsupported");
        await Assert.That(ex.Message).Contains("reported no models");
    }

    [Test]
    public async Task Waits_for_every_injected_mcp_server() {
        var time    = new FakeTimeProvider();
        var listed  = new List<string> { "a" };
        var client  = new FakeClient((m, _) => m switch {
            "GetAuthStatus"             => Json("""{"authResult":{"hasValidAuth":true}}"""),
            "GetCascadeModelConfigData" => Json(Catalog(true)),
            "GetMcpServerStates"        => Json(Mcp([.. listed])),
            _                           => Json("{}")
        });
        var task = LanguageServerStartup.WaitReadyAsync(new FakeProcess(), Version, client, ["a", "b"], time, Deadline, CancellationToken.None);

        for (var i = 0; i < 40; i++) { time.Advance(TimeSpan.FromMilliseconds(250)); await Task.Yield(); }
        await Assert.That(task.IsCompleted).IsFalse();

        listed.Add("b");
        await Drive(time, task);
        await task;
    }

    [Test]
    public async Task Missing_mcp_server_times_out_with_names() {
        var time = new FakeTimeProvider();
        var ex   = await Failure(
            LanguageServerStartup.WaitReadyAsync(new FakeProcess(), Version, Healthy(mcp: ["a"]), ["a", "b"], time, Deadline, CancellationToken.None),
            time
        );

        await Assert.That(ex.Code).IsEqualTo("antigravity_app_engine_mcp_timeout");
        await Assert.That(ex.Details).Contains("b");
    }

    [Test]
    [Arguments("GetStatus")]
    [Arguments("GetAuthStatus")]
    [Arguments("GetCascadeModelConfigData")]
    public async Task A_call_that_never_answers_fails_at_the_deadline(string method) {
        var time = new FakeTimeProvider();
        var ex   = await Failure(
            LanguageServerStartup.WaitReadyAsync(new FakeProcess { Log = "tail" }, Version, new HangingClient(method), [], time, Deadline, CancellationToken.None),
            time
        );

        await Assert.That(ex.Code).IsEqualTo("antigravity_app_engine_unsupported");
        await Assert.That(ex.Details).Contains($"method={method}").And.Contains("tail");
    }

    [Test]
    public async Task Caller_cancellation_during_a_hung_call_propagates() {
        var time = new FakeTimeProvider();
        using var cts = new CancellationTokenSource();
        var task = LanguageServerStartup.WaitReadyAsync(new FakeProcess(), Version, new HangingClient("GetStatus"), [], time, Deadline, cts.Token);

        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await task);
    }
}
