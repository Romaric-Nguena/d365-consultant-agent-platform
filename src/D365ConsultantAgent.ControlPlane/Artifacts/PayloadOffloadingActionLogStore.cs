using System.Text;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.ControlPlane.Artifacts;

/// <summary>
/// Correlation utility between the action log and the artifact store (cadrage §7.6): payloads
/// larger than the threshold are automatically moved to an artifact and referenced from the
/// journal row — the control database stays light.
/// </summary>
public sealed class PayloadOffloadingActionLogStore : IActionLogStore
{
    /// <summary>Default inline payload budget: 4 KiB of UTF-8 JSON.</summary>
    public const int DefaultInlinePayloadMaxBytes = 4096;

    private readonly IActionLogStore _inner;
    private readonly IArtifactStore _artifacts;
    private readonly int _inlinePayloadMaxBytes;

    public PayloadOffloadingActionLogStore(
        IActionLogStore inner,
        IArtifactStore artifacts,
        int inlinePayloadMaxBytes = DefaultInlinePayloadMaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inlinePayloadMaxBytes);
        _inner = inner;
        _artifacts = artifacts;
        _inlinePayloadMaxBytes = inlinePayloadMaxBytes;
    }

    public async Task<ActionLogEntry> AppendAsync(ActionLogEntry entry, CancellationToken cancellationToken = default)
    {
        var payload = entry.PayloadJson;
        if (payload is not null && Encoding.UTF8.GetByteCount(payload) > _inlinePayloadMaxBytes)
        {
            var location = new ArtifactLocation(entry.WorkItemId, entry.RunId, $"actionlog/{Guid.NewGuid():N}.json");
            await using var content = new MemoryStream(Encoding.UTF8.GetBytes(payload));

            entry.ArtifactRef = await _artifacts.SaveAsync(location, content, "application/json", cancellationToken);
            entry.PayloadJson = null;
        }

        return await _inner.AppendAsync(entry, cancellationToken);
    }

    public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        return _inner.GetByRunAsync(runId, cancellationToken);
    }

    public Task<string?> LastWriteToolSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken = default)
    {
        return _inner.LastWriteToolSinceAsync(sinceUtc, cancellationToken);
    }
}
