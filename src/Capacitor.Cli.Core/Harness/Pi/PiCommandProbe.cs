using System.Text.Json;
using Capacitor.Cli.Core.Accounts;

namespace Capacitor.Cli.Core.Harness.Pi;

/// <summary>Never sends a prompt, so no model call is made. Null when Pi could not be asked.</summary>
public static class PiCommandProbe {
    public static async Task<IReadOnlyList<HostedAgentCommand>?> ProbeAsync(
            HarnessRegistry   harnesses,
            string            workingDir,
            TimeProvider      time,
            TimeSpan          timeout,
            Action<string>    log,
            CancellationToken ct) {
        if (harnesses.ResolveLaunchable(HarnessId.Pi) is not { } exe) return null;

        using var process = CliProcess.TryStart(PiRpcProbe.StartInfo(exe, workingDir), log);
        if (process is null) return null;
        process.BeginErrorReadLine();

        using var deadline = new CancellationTokenSource(timeout, time);
        using var linked   = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        try {
            await process.StandardInput.WriteAsync(($$"""{"type":"{{PiCommands.Command}}"}""" + "\n").AsMemory(), linked.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(linked.Token).ConfigureAwait(false);

            // Stdin stays open until the answer: Pi takes EOF as shutdown without finishing a command in flight.
            while (await process.StandardOutput.ReadLineAsync(linked.Token).ConfigureAwait(false) is { } line) {
                if (Answer(line) is { } answer) {
                    using (answer) return PiCommands.Extract(answer.RootElement);
                }
            }

            return null;
        } catch (Exception ex) {
            log($"pi command probe failed: {ex.Message}");
            return null;
        } finally {
            await VendorProcess.ShutDownAsync(process, time).ConfigureAwait(false);
        }
    }

    /// <summary>The line answering the probe's command, or null for any other.</summary>
    static JsonDocument? Answer(string line) {
        try {
            var doc = JsonDocument.Parse(line);
            if (PiRpcProbe.Answers(doc.RootElement, PiCommands.Command)) return doc;

            doc.Dispose();
            return null;
        } catch (JsonException) {
            return null;
        }
    }
}
