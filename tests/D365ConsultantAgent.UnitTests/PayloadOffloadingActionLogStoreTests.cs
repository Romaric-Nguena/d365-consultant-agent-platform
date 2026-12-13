using System.Text;
using D365ConsultantAgent.ControlPlane.Artifacts;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class PayloadOffloadingActionLogStoreTests
{
    private sealed class RecordingActionLogStore : IActionLogStore
    {
        public List<ActionLogEntry> Appended { get; } = [];

        public Task<ActionLogEntry> AppendAsync(ActionLogEntry entry, CancellationToken cancellationToken = default)
        {
            Appended.Add(entry);
            return Task.FromResult(entry);
        }

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>(Appended.Where(e => e.RunId == runId).ToList());

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class InMemoryArtifactStore : IArtifactStore
    {
        public Dictionary<string, byte[]> Saved { get; } = [];

        public async Task<string> SaveAsync(ArtifactLocation location, Stream content, string contentType = "application/octet-stream", CancellationToken cancellationToken = default)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var reference = $"tenant_t/{location.WorkItemId}/{location.RunId:D}/{location.Name}";
            Saved[reference] = buffer.ToArray();
            return reference;
        }

        public Task<Stream> OpenReadAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(Saved[reference]));

        public Task<bool> ExistsAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(Saved.ContainsKey(reference));
    }

    private readonly RecordingActionLogStore _inner = new();
    private readonly InMemoryArtifactStore _artifacts = new();

    private PayloadOffloadingActionLogStore CreateStore(int threshold = 64) => new(_inner, _artifacts, threshold);

    [Fact]
    public async Task Small_payload_stays_inline()
    {
        var store = CreateStore();

        var entry = await store.AppendAsync(new ActionLogEntry
        {
            RunId = Guid.NewGuid(),
            WorkItemId = "WI-1",
            ToolName = "small_tool",
            PayloadJson = """{"ok":true}""",
        });

        entry.PayloadJson.Should().Be("""{"ok":true}""");
        entry.ArtifactRef.Should().BeNull();
        _artifacts.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task Large_payload_is_offloaded_to_an_artifact()
    {
        var store = CreateStore(threshold: 64);
        var largePayload = $$"""{"data":"{{new string('x', 500)}}"}""";

        var entry = await store.AppendAsync(new ActionLogEntry
        {
            RunId = Guid.NewGuid(),
            WorkItemId = "WI-2",
            ToolName = "big_tool",
            PayloadJson = largePayload,
        });

        entry.PayloadJson.Should().BeNull("the payload must move out of the control database");
        entry.ArtifactRef.Should().NotBeNullOrWhiteSpace().And.Contain("WI-2").And.Contain("actionlog/");
        Encoding.UTF8.GetString(_artifacts.Saved[entry.ArtifactRef!]).Should().Be(largePayload);
        _inner.Appended.Should().ContainSingle().Which.Should().BeSameAs(entry);
    }

    [Fact]
    public async Task Null_payload_passes_through_untouched()
    {
        var store = CreateStore();

        var entry = await store.AppendAsync(new ActionLogEntry
        {
            RunId = Guid.NewGuid(),
            WorkItemId = "WI-3",
            ToolName = "no_payload_tool",
        });

        entry.PayloadJson.Should().BeNull();
        entry.ArtifactRef.Should().BeNull();
        _artifacts.Saved.Should().BeEmpty();
    }
}
