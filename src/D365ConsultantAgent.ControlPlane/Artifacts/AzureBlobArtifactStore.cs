using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.ControlPlane.Artifacts;

/// <summary>
/// Azure Blob implementation of <see cref="IArtifactStore"/> (Azurite in dev). One container
/// for all artifacts; blob names carry the tenant prefix, and reads are confined to the
/// ambient tenant.
/// </summary>
public sealed class AzureBlobArtifactStore : IArtifactStore
{
    private readonly BlobContainerClient _container;
    private readonly ITenantContext _tenant;

    public AzureBlobArtifactStore(BlobContainerClient container, ITenantContext tenant)
    {
        _container = container;
        _tenant = tenant;
    }

    public async Task<string> SaveAsync(
        ArtifactLocation location,
        Stream content,
        string contentType = "application/octet-stream",
        CancellationToken cancellationToken = default)
    {
        var reference = ArtifactReference.Build(_tenant.TenantSchema, location);

        await _container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        await _container.GetBlobClient(reference).UploadAsync(
            content,
            new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } },
            cancellationToken);

        return reference;
    }

    public async Task<Stream> OpenReadAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArtifactReference.EnsureOwnedByTenant(reference, _tenant.TenantSchema);

        try
        {
            var response = await _container.GetBlobClient(reference).DownloadStreamingAsync(cancellationToken: cancellationToken);
            return response.Value.Content;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException($"Artifact '{reference}' does not exist.", reference, ex);
        }
    }

    public async Task<bool> ExistsAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArtifactReference.EnsureOwnedByTenant(reference, _tenant.TenantSchema);

        try
        {
            return (await _container.GetBlobClient(reference).ExistsAsync(cancellationToken)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }
}
