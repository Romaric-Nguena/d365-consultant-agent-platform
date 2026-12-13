using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-002 acceptance criterion 3: the action log is append-only — the store exposes no
/// update/delete, and the DbContext refuses any mutation of tracked entries (invariant I5).
/// </summary>
[Collection("postgres")]
public class ActionLogAppendOnlyTests
{
    private readonly PostgresContainerFixture _fixture;

    public ActionLogAppendOnlyTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private ControlPlaneDbContext CreateContext() =>
        new(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, "log_a"));

    private async Task<ControlPlaneDbContext> CreateProvisionedContextWithEntryAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync("log_a");
        var db = CreateContext();
        await new ActionLogStore(db).AppendAsync(new ActionLogEntry
        {
            RunId = Guid.NewGuid(),
            WorkItemId = "WI-3001",
            ToolName = "create_fix_solution",
            PayloadJson = """{"solution":"FIX_CTS_3001_test"}""",
        });
        return db;
    }

    [Fact]
    public async Task Append_and_read_back_work()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync("log_a");
        var runId = Guid.NewGuid();

        await using var db = CreateContext();
        var store = new ActionLogStore(db);
        await store.AppendAsync(new ActionLogEntry { RunId = runId, WorkItemId = "WI-3000", ToolName = "tool_one" });
        await store.AppendAsync(new ActionLogEntry { RunId = runId, WorkItemId = "WI-3000", ToolName = "tool_two" });

        var entries = await store.GetByRunAsync(runId);

        entries.Should().HaveCount(2);
        entries.Select(e => e.ToolName).Should().ContainInOrder("tool_one", "tool_two");
    }

    [Fact]
    public async Task Updating_a_journal_entry_is_refused()
    {
        await using var db = await CreateProvisionedContextWithEntryAsync();
        var entry = db.ActionLog.Local.Single();

        entry.Outcome = ActionOutcome.Error;
        var act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*append-only*");
    }

    [Fact]
    public async Task Deleting_a_journal_entry_is_refused()
    {
        await using var db = await CreateProvisionedContextWithEntryAsync();
        var entry = db.ActionLog.Local.Single();

        db.ActionLog.Remove(entry);
        var act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*append-only*");
    }
}
