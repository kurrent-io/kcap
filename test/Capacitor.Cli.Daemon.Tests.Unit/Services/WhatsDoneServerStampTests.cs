using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// The server a what's-done child is told to post to.
public class WhatsDoneServerStampTests {
    [Test]
    public async Task A_profile_travels_by_name_with_the_daemons_server_as_the_expectation() {
        var env = new Dictionary<string, string?> { [ProfileOverrides.UrlVar] = "https://inherited.example.com" };

        AgentOrchestrator.StampWhatsDoneServer(env, "work", "https://a.example.com");

        await Assert.That(env).IsEquivalentTo(new Dictionary<string, string?> {
            [ProfileOverrides.ProfileVar]     = "work",
            [DaemonRunner.BootCarriers.Expect] = "https://a.example.com",
        });
    }

    [Test]
    public async Task No_profile_leaves_the_server_url_alone_to_name_it() {
        var env = new Dictionary<string, string?>();

        AgentOrchestrator.StampWhatsDoneServer(env, null, "https://a.example.com");

        await Assert.That(env).IsEquivalentTo(new Dictionary<string, string?> { [ProfileOverrides.UrlVar] = "https://a.example.com" });
    }
}
