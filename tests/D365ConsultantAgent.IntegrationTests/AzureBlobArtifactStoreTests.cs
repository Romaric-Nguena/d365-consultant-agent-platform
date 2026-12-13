using System.Text;
using Azure.Storage.Blobs;
using D365ConsultantAgent.ControlPlane.Artifacts;
using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>F-004: artifact save/read on the Azure Blob implementation (Azurite).</summary>
[Collection("azurite")]
public class AzureBlobArtifactStoreTests
{
    private sealed class FakeTenantContext : ITenantContext
    {
        public FakeTenantContext(string schema) => TenantSchema = schema;

        public string TenantSchema { get; }
    }

    private readonly AzuriteContainerFixture _fixture;

    public AzureBlobArtifactStoreTests(AzuriteContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private AzureBlobArtifactStore CreateStore(string tenant = "blob_a") => new(
        new BlobContainerClient(_fixture.BlobConnectionString, "artifacts"),
        new FakeTenantContext(tenant));

    [Fact]
    public async Task Save_then_read_roundtrips_on_azurite()
    {
        var store = CreateStore();
        var location = new ArtifactLocation("WI-77", Guid.NewGuid(), "reports/delivery.md");

        var reference = await store.SaveAsync(
            location, new MemoryStream(Encoding.UTF8.GetBytes("# Delivery report")), "text/markdown");

        reference.Should().StartWith("blob_a/WI-77/");
        (await store.ExistsAsync(reference)).Should().BeTrue();
        await using var stream = await store.OpenReadAsync(reference);
        (await new StreamReader(stream).ReadToEndAsync()).Should().Be("# Delivery report");
    }

    [Fact]
    public async Task Missing_blob_read_throws_file_not_found()
    {
        var store = CreateStore();
        var act = () => store.OpenReadAsync($"blob_a/WI-77/{Guid.NewGuid():D}/absent.json");

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task Reading_another_tenants_blob_reference_is_refused()
    {
        var storeA = CreateStore("blob_a");
        var reference = await storeA.SaveAsync(
            new ArtifactLocation("WI-78", Guid.NewGuid(), "a.json"),
            new MemoryStream("{}"u8.ToArray()));

        var storeB = CreateStore("blob_b");
        var act = () => storeB.OpenReadAsync(reference);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }
}
