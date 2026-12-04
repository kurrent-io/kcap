using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Core.Tests.Unit.Config;

public class PlistJsonTests {
    internal const string WithDateAndData = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>PayloadInstalled</key>
            <date>2026-12-01T10:00:00Z</date>
            <key>PayloadBlob</key>
            <data>AAEC</data>
            <key>PayloadVersion</key>
            <integer>1</integer>
            <key>profiles</key>
            <dict>
                <key>default</key>
                <dict>
                    <key>server_url</key>
                    <string>https://corp.example</string>
                    <key>git_hook</key>
                    <false/>
                    <key>excluded_repos</key>
                    <array>
                        <string>corp/secret</string>
                        <date>2026-12-01T10:00:00Z</date>
                    </array>
                </dict>
            </dict>
        </dict>
        </plist>
        """;

    [Test]
    public async Task Date_and_data_values_are_left_out_and_the_rest_kept() {
        var json = PlistJson.FromXml(WithDateAndData)!;

        await Assert.That(json.ContainsKey("PayloadInstalled")).IsFalse();
        await Assert.That(json.ContainsKey("PayloadBlob")).IsFalse();
        await Assert.That(json["PayloadVersion"]!.GetValue<long>()).IsEqualTo(1);

        var profile = json["profiles"]!["default"]!;
        await Assert.That(profile["server_url"]!.GetValue<string>()).IsEqualTo("https://corp.example");
        await Assert.That(profile["git_hook"]!.GetValue<bool>()).IsFalse();
        await Assert.That(profile["excluded_repos"]!.AsArray().Select(n => n!.GetValue<string>())).IsEquivalentTo(["corp/secret"]);
    }

    [Test]
    [Arguments("not xml")]
    [Arguments("<plist version=\"1.0\"><array/></plist>")]
    public async Task Anything_but_a_plist_dictionary_is_refused(string xml) =>
        await Assert.That(PlistJson.FromXml(xml)).IsNull();
}
