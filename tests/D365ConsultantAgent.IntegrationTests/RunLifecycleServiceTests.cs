using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Services;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>F-005: run lifecycle — one active run per work item, state machine enforced in persistence.</summary>
[Collection("postgres")]
public class RunLifecycleServiceTests
{
    private const string Tenant = "life_a";

    private readonly PostgresContainerFixture _fixture;

    public RunLifecycleServiceTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<ControlPlaneDbContext> CreateProvisionedContextAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        return new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));
    }

    [Fact]
    public async Task Start_run_begins_in_analysis_and_duplicate_active_run_is_refused()
    {
        await using var db = await CreateProvisionedContextAsync();
        var service = new RunLifecycleService(db, TimeProvider.System);

        var run = await service.StartRunAsync("WI-5001", RunType.Evolution, "Add column");
        run.State.Should().Be(RunState.Analysis);

        var act = () => service.StartRunAsync("WI-5001");
        (await act.Should().ThrowAsync<DuplicateActiveRunException>())
            .Which.ExistingRunId.Should().Be(run.Id);
    }

    [Fact]
    public async Task Closed_run_frees_the_work_item_for_a_new_run()
    {
        await using var db = await CreateProvisionedContextAsync();
        var service = new RunLifecycleService(db, TimeProvider.System);

        var first = await service.StartRunAsync("WI-5002");
        foreach (var state in new[]
        {
            RunState.AwaitingG1, RunState.Implementation, RunState.Quality, RunState.AwaitingG2, RunState.Closed,
        })
        {
            await service.TransitionAsync(first.Id, state);
        }

        (await service.GetAsync(first.Id))!.ClosedAtUtc.Should().NotBeNull();

        var second = await service.StartRunAsync("WI-5002");
        second.Id.Should().NotBe(first.Id);
    }

    [Fact]
    public async Task Illegal_transition_is_refused_and_state_is_not_persisted()
    {
        await using var db = await CreateProvisionedContextAsync();
        var service = new RunLifecycleService(db, TimeProvider.System);
        var run = await service.StartRunAsync("WI-5003");

        // Skipping gate G1 (Analysis → Implementation) must be impossible (invariant I2).
        var act = () => service.TransitionAsync(run.Id, RunState.Implementation);
        await act.Should().ThrowAsync<InvalidRunStateTransitionException>();

        await using var freshDb = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));
        var persisted = await new RunLifecycleService(freshDb, TimeProvider.System).GetAsync(run.Id);
        persisted!.State.Should().Be(RunState.Analysis, "the illegal transition must not leak to the database");
    }

    [Fact]
    public async Task Transition_on_unknown_run_throws_run_not_found()
    {
        await using var db = await CreateProvisionedContextAsync();
        var service = new RunLifecycleService(db, TimeProvider.System);

        var act = () => service.TransitionAsync(Guid.NewGuid(), RunState.AwaitingG1);
        await act.Should().ThrowAsync<RunNotFoundException>();
    }
}
