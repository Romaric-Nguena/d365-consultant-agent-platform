using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.ControlPlane.Artifacts;

/// <summary>
/// Development implementation of <see cref="IArtifactStore"/>: artifacts live under a local
/// root directory, mirroring the reference layout. Reads are confined to the root and to the
/// ambient tenant.
/// </summary>
public sealed class FileSystemArtifactStore : IArtifactStore
{
    private readonly string _rootPath;
    private readonly ITenantContext _tenant;

    public FileSystemArtifactStore(string rootPath, ITenantContext tenant)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        _rootPath = Path.GetFullPath(rootPath);
        _tenant = tenant;
    }

    public async Task<string> SaveAsync(
        ArtifactLocation location,
        Stream content,
        string contentType = "application/octet-stream",
        CancellationToken cancellationToken = default)
    {
        var reference = ArtifactReference.Build(_tenant.TenantSchema, location);
        var fullPath = ResolvePath(reference);

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await using var file = File.Create(fullPath);
        await content.CopyToAsync(file, cancellationToken);

        return reference;
    }

    public Task<Stream> OpenReadAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArtifactReference.EnsureOwnedByTenant(reference, _tenant.TenantSchema);
        var fullPath = ResolvePath(reference);

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Artifact '{reference}' does not exist.", reference);
        }

        return Task.FromResult<Stream>(File.OpenRead(fullPath));
    }

    public Task<bool> ExistsAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArtifactReference.EnsureOwnedByTenant(reference, _tenant.TenantSchema);
        return Task.FromResult(File.Exists(ResolvePath(reference)));
    }

    private string ResolvePath(string reference)
    {
        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, reference.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(_rootPath, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Artifact reference '{reference}' escapes the artifact root.", nameof(reference));
        }

        return fullPath;
    }
}
