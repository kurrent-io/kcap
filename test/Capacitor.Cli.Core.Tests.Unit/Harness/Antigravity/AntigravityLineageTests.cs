using Capacitor.Cli.Core.Harness.Antigravity;
using static Capacitor.Tests.Helpers.ProtobufBytes;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Antigravity;

public class AntigravityLineageTests {
    const string Self   = "23e2edc3-c77c-4e87-800c-1d087daf6379";
    const string Parent = "b3890ea7-36d2-4bd3-b7cf-186efc4a971e";

    public static IEnumerable<Func<(byte[] Blob, string? Parent)>> Blobs() {
        yield return () => (AgyTrajectoryMetadata(Self, Parent), Parent);
        yield return () => (AgyTrajectoryMetadata(Self, null), null);
        yield return () => (AgyTrajectoryMetadata(Self, Self), null);
        yield return () => (AgyTrajectoryMetadata(Self, Guid.Parse(Self).ToString("N")), null);
        yield return () => (AgyTrajectoryMetadata(Self, "not-a-conversation"), null);
        yield return () => ([0xff, 0xff, 0xff], null);
    }

    /// <summary>Only a GUID-shaped parent other than the conversation itself, in either form, names one.</summary>
    [Test]
    [MethodDataSource(nameof(Blobs))]
    public async Task Decode_reads_the_parent_a_started_conversation_names(byte[] blob, string? parent) =>
        await Assert.That(AntigravityLineage.Decode(blob, Self).ParentConversationId).IsEqualTo(parent);
}
