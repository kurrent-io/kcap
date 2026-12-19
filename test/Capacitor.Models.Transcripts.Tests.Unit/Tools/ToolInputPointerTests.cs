using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Tests.Unit.Tools;

public class ToolInputPointerTests {
    static readonly Struct Sample = Struct.Parser.ParseJson("""{"a/b":{"~c":"escaped"},"list":["zero","one"],"n":1,"":"empty key"}""");

    [Test]
    [Arguments("/a~1b/~0c", "escaped")]
    [Arguments("/list/1", "one")]
    [Arguments("/", "empty key")]
    public async Task A_pointer_names_a_value(string path, string text) => await Assert.That(ToolInputPointer.Resolve(Sample, path)!.StringValue).IsEqualTo(text);

    [Test]
    [Arguments("")]
    [Arguments("list/1")]
    [Arguments("/list/2")]
    [Arguments("/list/01")]
    [Arguments("/list/-1")]
    [Arguments("/list/-")]
    [Arguments("/a~2b")]
    [Arguments("/a~")]
    [Arguments("/n/0")]
    [Arguments("/0/0/0/0/0/0/0/0/0/0/0/0/0/0/0/0/0")]
    public async Task Anything_else_names_nothing(string path) => await Assert.That(ToolInputPointer.Resolve(Sample, path)).IsNull();

    [Test]
    public async Task Building_a_pointer_escapes_its_keys() => await Assert.That(ToolInputPointer.Of("a/b", "~c", 3)).IsEqualTo("/a~1b/~0c/3");
}
