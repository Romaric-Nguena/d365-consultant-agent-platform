using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class FixSolutionServiceTests
{
    private sealed class FakeRuns : IRunLifecycleService
    {
        public Run? Run { get; set; }

        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult(Run?.Id == runId ? Run : null);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeProfiles : IClientProfileRepository
    {
        public ClientProfile? Profile { get; set; }

        public Task<ClientProfile?> GetAsync(CancellationToken ct = default) => Task.FromResult(Profile);

        public Task<ClientProfile> UpsertAsync(ClientProfile p, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public List<DataversePublisher> Publishers { get; } = [];

        public DataverseSolutionSpec? CreatedSpec { get; private set; }

        public Guid NextSolutionId { get; } = Guid.NewGuid();

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(Publishers);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default)
        {
            CreatedSpec = spec;
            return Task.FromResult(NextSolutionId);
        }
    }

    private sealed class FakeRunRepository : IRunRepository
    {
        public Run? Updated { get; private set; }

        public Task<Run> AddAsync(Run run, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Run?> GetAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<Run>> ListAsync(RunState? state = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task UpdateAsync(Run run, CancellationToken ct = default)
        {
            Updated = run;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeJournal : IActionLogStore
    {
        public List<ActionLogEntry> Entries { get; } = [];

        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default)
        {
            Entries.Add(e);
            return Task.FromResult(e);
        }

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>(Entries.Where(e => e.RunId == r).ToList());

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class FakeUsage : IUsageRecorder
    {
        public List<(UsageKind Kind, string? Metadata)> Records { get; } = [];

        public Task RecordAsync(UsageKind kind, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default)
        {
            Records.Add((kind, m));
            return Task.CompletedTask;
        }
    }

    private readonly FakeRuns _runs = new();
    private readonly FakeRunRepository _runRepository = new();
    private readonly FakeProfiles _profiles = new();
    private readonly FakeGateway _gateway = new();
    private readonly FakeJournal _journal = new();
    private readonly FakeUsage _usage = new();

    private FixSolutionService CreateService() => new(_runs, _runRepository, _profiles, _gateway, _journal, _usage);

    private Run ArrangeNominal()
    {
        var run = new Run { WorkItemId = "WI-1001", Summary = "Fix reminder delay" };
        _runs.Run = run;
        _profiles.Profile = new ClientProfile
        {
            Name = "ACME",
            DefaultPublisher = "acmepub",
            AllowedPublishersJson = """["acmepub","acmeservice"]""",
        };
        _gateway.Publishers.AddRange(
        [
            new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false),
            new DataversePublisher(Guid.NewGuid(), "acmeservice", "Acme Service", "svc", false),
            new DataversePublisher(Guid.NewGuid(), "DefaultPublisherorg", "Default", "new", true),
        ]);
        return run;
    }

    [Fact]
    public async Task Creates_fix_with_profile_default_publisher_and_conventional_name()
    {
        var run = ArrangeNominal();

        var result = await CreateService().CreateFixSolutionAsync(run.Id, "delai_relance");

        result.UniqueName.Should().Be("FIX_CTS_WI1001_delai_relance");
        result.PublisherUniqueName.Should().Be("acmepub");
        result.SolutionId.Should().Be(_gateway.NextSolutionId);
        _runRepository.Updated!.FixSolutionUniqueName.Should().Be(result.UniqueName, "the run must remember its FIX");
        _gateway.CreatedSpec!.Description.Should().Contain("WI-1001");
        _gateway.CreatedSpec.Version.Should().Be("1.0.0");
        _journal.Entries.Should().ContainSingle(e => e.Outcome == ActionOutcome.Success);
        _usage.Records.Should().ContainSingle().Which.Metadata.Should().Contain("success");
    }

    [Fact]
    public async Task Explicit_whitelisted_publisher_is_honoured()
    {
        var run = ArrangeNominal();

        var result = await CreateService().CreateFixSolutionAsync(run.Id, "delai_relance", "acmeservice");

        result.UniqueName.Should().Be("FIX_SVC_WI1001_delai_relance");
    }

    [Fact]
    public async Task Publisher_outside_whitelist_is_refused_and_journaled()
    {
        var run = ArrangeNominal();

        var act = () => CreateService().CreateFixSolutionAsync(run.Id, "delai_relance", "rogue_publisher");

        (await act.Should().ThrowAsync<PublisherNotAllowedException>())
            .Which.Reason.Should().Contain("whitelist");
        _gateway.CreatedSpec.Should().BeNull("nothing must be created on refusal");
        _journal.Entries.Should().ContainSingle(e => e.Outcome == ActionOutcome.Refused);
        _usage.Records.Should().ContainSingle().Which.Metadata.Should().Contain("refused");
    }

    [Fact]
    public async Task Dataverse_default_publisher_is_refused_even_when_whitelisted()
    {
        var run = ArrangeNominal();
        _profiles.Profile!.AllowedPublishersJson = """["DefaultPublisherorg"]""";

        var act = () => CreateService().CreateFixSolutionAsync(run.Id, "delai_relance", "DefaultPublisherorg");

        (await act.Should().ThrowAsync<PublisherNotAllowedException>())
            .Which.Reason.Should().Contain("I8");
    }

    [Fact]
    public async Task Publisher_absent_from_environment_is_refused()
    {
        var run = ArrangeNominal();
        _profiles.Profile!.AllowedPublishersJson = """["ghostpub"]""";

        var act = () => CreateService().CreateFixSolutionAsync(run.Id, "delai_relance", "ghostpub");

        (await act.Should().ThrowAsync<PublisherNotAllowedException>())
            .Which.Reason.Should().Contain("does not exist");
    }

    [Fact]
    public async Task Missing_profile_or_whitelist_is_refused()
    {
        var run = ArrangeNominal();
        _profiles.Profile = null;

        var noProfile = () => CreateService().CreateFixSolutionAsync(run.Id, "delai_relance");
        await noProfile.Should().ThrowAsync<ClientProfileMissingException>();

        _profiles.Profile = new ClientProfile { Name = "ACME", DefaultPublisher = "acmepub" };
        var noWhitelist = () => CreateService().CreateFixSolutionAsync(run.Id, "delai_relance");
        (await noWhitelist.Should().ThrowAsync<ClientProfileMissingException>())
            .Which.Message.Should().Contain("whitelist");
    }

    [Theory]
    [InlineData("Delai")] // uppercase
    [InlineData("1delai")] // starts with digit
    [InlineData("delai relance")] // space
    [InlineData("a")] // too short
    public async Task Invalid_slug_is_refused(string slug)
    {
        var run = ArrangeNominal();

        var act = () => CreateService().CreateFixSolutionAsync(run.Id, slug);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Second_fix_for_the_same_run_is_refused()
    {
        var run = ArrangeNominal();
        run.FixSolutionUniqueName = "FIX_CTS_WI1001_existing";

        var act = () => CreateService().CreateFixSolutionAsync(run.Id, "delai_relance");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("already has a FIX");
    }

    [Fact]
    public async Task Unknown_run_is_refused()
    {
        ArrangeNominal();

        var act = () => CreateService().CreateFixSolutionAsync(Guid.NewGuid(), "delai_relance");

        await act.Should().ThrowAsync<RunNotFoundException>();
    }
}
