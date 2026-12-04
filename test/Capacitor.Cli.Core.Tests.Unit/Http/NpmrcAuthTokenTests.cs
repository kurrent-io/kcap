using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Core.Tests.Unit.Http;

/// <summary>The token is the one npm would send the request: the most specific matching entry holding a token,
/// read as npm reads the file: the last assignment to a key wins, and an unquoted ; or # starts a comment;
/// its environment references expanded; hosts match in any case, paths exactly, and no token goes over http.</summary>
public class NpmrcAuthTokenTests {
    static string? Env(string name) => name switch { "NPM_TOKEN" => "from-env", "NPM_HOST" => "npm.example.com", _ => null };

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
    [Arguments("https://npm.example.com/", "//${NPM_HOST}/:_authToken=host-from-env", "host-from-env")]
    [Arguments("https://npm.example.com/", "//${UNSET}/:_authToken=unset-host", null)]
    [Arguments("https://npm.example.com/", "//:_authToken=hostless", null)]
    [Arguments("https://npm.example.com/", "//${UNSET?}/:_authToken=hostless-after-expansion", null)]
    public async Task The_most_specific_entry_for_the_registry_supplies_the_token(string registry, string npmrc, string? expected) =>
        await Assert.That(NpmrcAuthToken.Find(new Uri(registry), npmrc, Env)).IsEqualTo(expected);

    /// <summary>The file npm reads: <c>npm_config_userconfig</c>, its <c>${VAR}</c> references expanded and a leading
    /// <c>~/</c> resolved under the home as npm does, otherwise the home's <c>.npmrc</c>.</summary>
    [Test]
    [Arguments(null, ".npmrc")]
    [Arguments("~/cfg/npmrc", "cfg/npmrc")]
    [Arguments("<home>/cfg/npmrc", "cfg/npmrc")]
    [Arguments("${HOME}/cfg/npmrc", "cfg/npmrc")]
    [Arguments(" ${HOME}/cfg/npmrc ", "cfg/npmrc")]
    public async Task The_user_config_npm_reads_supplies_the_token(string? userconfig, string file) {
        using var home = new TempDir();
        Directory.CreateDirectory(Path.Combine(home.Path, "cfg"));
        File.WriteAllText(Path.Combine(home.Path, file), "//npm.example.com/:_authToken=from-file\n");
        var setting = userconfig?.Replace("<home>", home.Path);

        var token = NpmrcAuthToken.Read(new Uri("https://npm.example.com/"), new UserHome(home.Path), n => n switch { "npm_config_userconfig" => setting, "HOME" => home.Path, _ => null });

        await Assert.That(token).IsEqualTo("from-file");
    }

    /// <summary>A userconfig that names no file, as <c>${VAR?}</c> of an unset variable does, gives no token.</summary>
    [Test]
    [Arguments("${UNSET?}")]
    [Arguments("${UNSET}")]
    public async Task A_userconfig_naming_no_file_gives_no_token(string userconfig) {
        using var home = new TempDir();
        File.WriteAllText(Path.Combine(home.Path, ".npmrc"), "//npm.example.com/:_authToken=from-home\n");

        var token = NpmrcAuthToken.Read(new Uri("https://npm.example.com/"), new UserHome(home.Path), n => n == "npm_config_userconfig" ? userconfig : null);

        await Assert.That(token).IsNull();
    }
}
