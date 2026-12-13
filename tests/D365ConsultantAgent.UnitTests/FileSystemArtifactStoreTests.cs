using System.Text;
using D365ConsultantAgent.ControlPlane.Artifacts;
using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class FileSystemArtifactStoreTests : IDisposable
{
    private sealed class FakeTenantContext : ITenantContext
    {
        public FakeTenantContext(string schema) => TenantSchema = schema;

        public string TenantSchema { get; }
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private FileSystemArtifactStore CreateStore(string tenant = "tenant_x") =>
        new(_root, new FakeTenantContext(tenant));

    private static MemoryStream Content(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task Save_then_read_roundtrips()
    {
        var store = CreateStore();
        var location = new ArtifactLocation("WI-42", Guid.NewGuid(), "exports/solution.zip");

        var reference = await store.SaveAsync(location, Content("artifact-body"));

        reference.Should().StartWith("tenant_x/WI-42/").And.EndWith("/exports/solution.zip");
        (await store.ExistsAsync(reference)).Should().BeTrue();
        await using var stream = await store.OpenReadAsync(reference);
        (await new StreamReader(stream).ReadToEndAsync()).Should().Be("artifact-body");
    }

    [Fact]
    public async Task Reading_another_tenants_reference_is_refused()
    {
        var storeA = CreateStore("tenant_a");
        var reference = await storeA.SaveAsync(new ArtifactLocation("WI-1", Guid.NewGuid(), "a.json"), Content("{}"));

        var storeB = CreateStore("tenant_b");
        var act = () => storeB.OpenReadAsync(reference);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task Path_traversal_names_are_refused()
    {
        var store = CreateStore();
        var act = () => store.SaveAsync(new ArtifactLocation("WI-1", Guid.NewGuid(), "../../evil.txt"), Content("x"));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Missing_artifact_read_throws_file_not_found()
    {
        var store = CreateStore();
        var act = () => store.OpenReadAsync($"tenant_x/WI-1/{Guid.NewGuid():D}/absent.json");

        await act.Should().ThrowAsync<FileNotFoundException>();
    }
}
