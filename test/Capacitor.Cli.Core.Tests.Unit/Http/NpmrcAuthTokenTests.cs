using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Core.Tests.Unit.Http;

/// <summary>The token is the one npm would send the registry: the most specific matching entry, with its
/// environment references expanded.</summary>
public class NpmrcAuthTokenTests {
    static string? Env(string name) => name == "NPM_TOKEN" ? "from-env" : null;

    [Test]
    [Arguments("https://npm.example.com/", "//npm.example.com/:_authToken=plain", "plain")]
    [Arguments("https://npm.example.com", "//npm.example.com/:_authToken = \"quoted\"", "quoted")]
    [Arguments("https://NPM.example.com/", "//npm.example.com/:_authToken=any-case", "any-case")]
    [Arguments("https://npm.example.com/repo/npm/", "//npm.example.com/:_authToken=host\n//npm.example.com/repo/npm/:_authToken=path", "path")]
    [Arguments("https://npm.example.com/repo/npm/", "//npm.example.com/repo/npm/:_authToken=path\n//npm.example.com/:_authToken=host", "path")]
    [Arguments("https://npm.example.com/repo/npm/", "//npm.example.com/:_authToken=host", "host")]
    [Arguments("https://npm.example.com/", "//npm.example.com/repo/:_authToken=elsewhere", null)]
    [Arguments("https://npm.example.com/", "//other.example.com/:_authToken=other", null)]
    [Arguments("https://npm.example.com:8443/", "//npm.example.com/:_authToken=no-port", null)]
    [Arguments("https://npm.example.com:8443/", "//npm.example.com:8443/:_authToken=port", "port")]
    [Arguments("https://npm.example.com/", "//npm.example.com/:_authToken=${NPM_TOKEN}", "from-env")]
    [Arguments("https://npm.example.com/", "//npm.example.com/:_authToken=${UNSET}", null)]
    [Arguments("https://npm.example.com/", "//npm.example.com/:_authToken=${UNSET?}", null)]
    [Arguments("https://npm.example.com/", "; //npm.example.com/:_authToken=commented", null)]
    [Arguments("https://npm.example.com/", "_authToken=unscoped", null)]
    public async Task The_most_specific_entry_for_the_registry_supplies_the_token(string registry, string npmrc, string? expected) =>
        await Assert.That(NpmrcAuthToken.Find(new Uri(registry), npmrc, Env)).IsEqualTo(expected);
}
