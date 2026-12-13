using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-002 acceptance criterion 2: Run CRUD works, and a query in tenant A never sees
/// tenant B data (schema-per-tenant isolation).
/// </summary>
[Collection("postgres")]
public class RunCrudAndIsolationTests
{
    private readonly PostgresContainerFixture _fixture;

    public RunCrudAndIsolationTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private ControlPlaneDbContext CreateContext(string schema) =>
        new(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, schema));

    [Fact]
    public async Task Run_crud_works_within_one_tenant()
    {
        var manager = new TenantSchemaManager(_fixture.ConnectionString);
        await manager.EnsureTenantAsync("crud_a");

        // Create
        Guid runId;
        await using (var db = CreateContext("crud_a"))
        {
            var repository = new RunRepository(db);
            var created = await repository.AddAsync(new Run
            {
                WorkItemId = "WI-1001",
                Type = RunType.Bug,
                Summary = "Fix overdue reminder delay",
            });
            runId = created.Id;
        }

        // Read + Update
        await using (var db = CreateContext("crud_a"))
        {
            var repository = new RunRepository(db);
            var loaded = await repository.GetAsync(runId);

            loaded.Should().NotBeNull();
            loaded!.WorkItemId.Should().Be("WI-1001");
            loaded.State.Should().Be(RunState.Analysis);

            loaded.State = RunState.AwaitingG1;
            await repository.UpdateAsync(loaded);
        }

        // Verify update + List + Delete
        await using (var db = CreateContext("crud_a"))
        {
            var repository = new RunRepository(db);

            (await repository.GetAsync(runId))!.State.Should().Be(RunState.AwaitingG1);
            (await repository.ListAsync(RunState.AwaitingG1)).Should().ContainSingle(r => r.Id == runId);

            await repository.DeleteAsync(runId);
            (await repository.GetAsync(runId)).Should().BeNull();
        }
    }

    [Fact]
    public async Task Tenant_a_data_is_invisible_from_tenant_b()
    {
        var manager = new TenantSchemaManager(_fixture.ConnectionString);
        await manager.EnsureTenantAsync("iso_a");
        await manager.EnsureTenantAsync("iso_b");

        Guid runId;
        await using (var dbA = CreateContext("iso_a"))
        {
            var created = await new RunRepository(dbA).AddAsync(new Run { WorkItemId = "WI-2001" });
            runId = created.Id;
        }

        await using (var dbB = CreateContext("iso_b"))
        {
            var repositoryB = new RunRepository(dbB);

            (await repositoryB.GetAsync(runId)).Should().BeNull("tenant B must never see tenant A data");
            (await repositoryB.ListAsync()).Should().BeEmpty();
        }

        await using (var dbA = CreateContext("iso_a"))
        {
            (await new RunRepository(dbA).GetAsync(runId)).Should().NotBeNull("tenant A still owns its data");
        }
    }
}
