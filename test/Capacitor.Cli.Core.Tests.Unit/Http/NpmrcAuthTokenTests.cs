using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Core.Tests.Unit.Http;

/// <summary>The token is the one npm would send the request: the most specific matching entry holding a token,
/// read as npm reads the file: the last assignment to a key wins, and an unquoted ; or # starts a comment;
/// its environment references expanded; hosts match in any case, paths exactly, and no token goes over http.</summary>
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
    [Arguments("https://npm.example.com/repo/", "//npm.example.com/:_authToken=host\n//npm.example.com/repo/:_authToken=${UNSET?}", "host")]
    [Arguments("https://npm.example.com/repo/", "//npm.example.com/:_authToken=host\n//npm.example.com/repo/:_authToken=", "host")]
    [Arguments("https://npm.example.com/repo/", "//npm.example.com/:_authToken=host\n//npm.example.com/repo/:_authToken=${UNSET}", null)]
    [Arguments("https://npm.example.com/private/", "//npm.example.com/Private/:_authToken=other-path", null)]
    [Arguments("https://npm.example.com/mirror/@kurrent/kcap/", "//npm.example.com/mirror/@kurrent/:_authToken=scoped", "scoped")]
    [Arguments("https://npm.example.com/repo/@kurrent/kcap/", "//npm.example.com/repo//:_authToken=double-slash", null)]
    [Arguments("http://npm.example.com/", "//npm.example.com/:_authToken=cleartext", null)]
    [Arguments("http://localhost:4873/", "//localhost:4873/:_authToken=loopback", null)]
    [Arguments("https://npm.example.com/", "; //npm.example.com/:_authToken=commented", null)]
    [Arguments("https://npm.example.com/", "_authToken=unscoped", null)]
    [Arguments("https://npm.example.com/", "//npm.example.com/:_authToken=old\n//npm.example.com/:_authToken=new", "new")]
    [Arguments("https://npm.example.com/repo/", "//npm.example.com/:_authToken=host\n//npm.example.com/repo/:_authToken=old\n//npm.example.com/repo/:_authToken=", "host")]
    [Arguments("https://npm.example.com/", "//npm.example.com/:_authToken=secret ; rotated", "secret")]
    [Arguments("https://npm.example.com/", "//npm.example.com/:_authToken=secret#note", "secret")]
    [Arguments("https://npm.example.com/", "//npm.example.com/:_authToken=a\\;b\\#c", "a;b#c")]
    [Arguments("https://npm.example.com/", "//npm.example.com/:_authToken=\"a;b#c\"", "a;b#c")]
    [Arguments("https://npm.example.com/repo/", "//npm.example.com/repo/:_authToken=slashed\n//npm.example.com/repo:_authToken=bare", "slashed")]
    [Arguments("https://npm.example.com/repo/x/", "//npm.example.com/repo:_authToken=bare", "bare")]
    [Arguments("https://npm.example.com/repo/", "//npm.example.com/re:_authToken=partial", null)]
    [Arguments("https://npm.example.com/", "//NPM.example.com:_authToken=host-only", "host-only")]
    public async Task The_most_specific_entry_for_the_registry_supplies_the_token(string registry, string npmrc, string? expected) =>
        await Assert.That(NpmrcAuthToken.Find(new Uri(registry), npmrc, Env)).IsEqualTo(expected);
}
