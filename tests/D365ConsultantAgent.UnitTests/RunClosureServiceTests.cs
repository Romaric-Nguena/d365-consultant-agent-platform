using System.Text;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class RunClosureServiceTests
{
    private sealed class FakeRuns : IRunLifecycleService
    {
        public Run? Run { get; set; }

        public List<RunState> Transitions { get; } = [];

        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult(Run?.Id == runId ? Run : null);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState target, CancellationToken ct = default)
        {
            RunStateMachine.EnsureTransition(Run!.State, target);
            Run.State = target;
            Transitions.Add(target);
            return Task.FromResult(Run);
        }
    }

    private sealed class FakeLocks : IComponentLockService
    {
        public int Released { get; private set; }

        public Task<LockAcquisitionResult> AcquireAsync(Guid r, string w, IReadOnlyCollection<LockRequest> c, TimeSpan? d = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> PurgeExpiredAsync(CancellationToken ct = default) => Task.FromResult(0);

        public Task<int> ReleaseAsync(Guid runId, CancellationToken ct = default)
        {
            Released = 2;
            return Task.FromResult(2);
        }
    }

    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public Dictionary<string, List<SolutionComponentInfo>> Components { get; } = [];

        public List<string> Calls { get; } = [];

        public override Task<IReadOnlyList<SolutionComponentInfo>> GetSolutionComponentsAsync(string solution, CancellationToken ct = default)
        {
            Calls.Add($"components:{solution}");
            return Task.FromResult<IReadOnlyList<SolutionComponentInfo>>(Components.GetValueOrDefault(solution, []));
        }

        public override Task<byte[]> ExportSolutionAsync(string solution, CancellationToken ct = default)
        {
            Calls.Add($"export:{solution}");
            return Task.FromResult(Encoding.UTF8.GetBytes("zip"));
        }

        public override Task DeleteSolutionAsync(string solution, CancellationToken ct = default)
        {
            Calls.Add($"delete:{solution}");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeArtifacts : IArtifactStore
    {
        public ArtifactLocation? Saved { get; private set; }

        public Task<string> SaveAsync(ArtifactLocation location, Stream content, string contentType = "application/octet-stream", CancellationToken ct = default)
        {
            Saved = location;
            return Task.FromResult($"tenant/{location.WorkItemId}/{location.RunId}/{location.Name}");
        }

        public Task<Stream> OpenReadAsync(string reference, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string reference, CancellationToken ct = default) => Task.FromResult(true);
    }

    private readonly FakeRuns _runs = new();
    private readonly FakeLocks _locks = new();
    private readonly FakeGateway _gateway = new();
    private readonly FakeArtifacts _artifacts = new();

    private RunClosureService CreateService() => new(_runs, _locks, _gateway, _artifacts);

    private Run ArrangeRun(string? fix = "FIX_FFT_WI9_delai", RunState state = RunState.Analysis)
    {
        var run = new Run { WorkItemId = "WI-9", FixSolutionUniqueName = fix, State = state };
        _runs.Run = run;
        return run;
    }

    [Fact]
    public async Task Happy_path_verifies_archives_deletes_releases_and_closes()
    {
        var run = ArrangeRun();
        var table = Guid.NewGuid();
        var optionSet = Guid.NewGuid();
        _gateway.Components["FIX_FFT_WI9_delai"] = [new(table, 1, 0), new(optionSet, 9, null)];
        _gateway.Components["REL_Sales"] = [new(table, 1, 0), new(optionSet, 9, null), new(Guid.NewGuid(), 61, null)];

        var result = await CreateService().CloseAsync(run.Id, "REL_Sales");

        result.ComponentsVerified.Should().Be(2);
        result.FixDeleted.Should().BeTrue();
        result.LocksReleased.Should().Be(2);
        result.RunState.Should().Be("Closed");
        result.FinalExportArtifactRef.Should().EndWith("fix-final.zip");
        _artifacts.Saved!.Value.Name.Should().Be("fix-final.zip");
        _gateway.Calls.Should().ContainInOrder(
            "export:FIX_FFT_WI9_delai", "delete:FIX_FFT_WI9_delai");
        _runs.Transitions.Should().EndWith(RunState.Closed, "the run walks the legal path to Closed");
        run.State.Should().Be(RunState.Closed);
    }

    [Fact]
    public async Task Missing_components_refuse_the_closure_and_nothing_is_deleted()
    {
        var run = ArrangeRun();
        var promoted = Guid.NewGuid();
        var forgotten = Guid.NewGuid();
        _gateway.Components["FIX_FFT_WI9_delai"] = [new(promoted, 1, 0), new(forgotten, 9, null)];
        _gateway.Components["REL_Sales"] = [new(promoted, 1, 0)];

        var act = () => CreateService().CloseAsync(run.Id, "REL_Sales");

        (await act.Should().ThrowAsync<PromotionIncompleteException>())
            .Which.Missing.Should().ContainSingle().Which.Should().Contain(forgotten.ToString());
        _gateway.Calls.Should().NotContain(c => c.StartsWith("delete:"), "the FIX container must survive");
        run.State.Should().Be(RunState.Analysis, "the run stays active until a complete promotion");
    }

    [Fact]
    public async Task Only_the_runs_own_fix_container_can_be_deleted()
    {
        var run = ArrangeRun(fix: "Sales_Core_v1");

        var act = () => CreateService().CloseAsync(run.Id, "REL_Sales");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("FIX_ prefix");
        _gateway.Calls.Should().BeEmpty("the guard fires before any Dataverse call");
    }

    [Fact]
    public async Task Release_solution_must_differ_from_the_fix()
    {
        var run = ArrangeRun();

        var act = () => CreateService().CloseAsync(run.Id, "FIX_FFT_WI9_delai");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Terminal_runs_cannot_be_closed_again()
    {
        var run = ArrangeRun(state: RunState.Escalated);

        var act = () => CreateService().CloseAsync(run.Id, "REL_Sales");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("Escalated");
    }

    [Fact]
    public async Task A_run_without_fix_has_nothing_to_close()
    {
        var run = ArrangeRun(fix: null);

        var act = () => CreateService().CloseAsync(run.Id, "REL_Sales");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("no FIX");
    }
}
