using System.Diagnostics;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Knowledge;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-202 acceptance criterion: the 10 reference queries return the expected results on a
/// controlled fixture set, under 500 ms each (real PostgreSQL).
/// </summary>
[Collection("postgres")]
public class KnowledgeSearchTests : IAsyncLifetime
{
    private const string Tenant = "kn_search";

    private readonly PostgresContainerFixture _fixture;
    private ControlPlaneDbContext? _db;
    private KnowledgeStore? _store;

    public KnowledgeSearchTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        _db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));
        _store = new KnowledgeStore(_db, TimeProvider.System);

        await _store.ReplaceSnapshotAsync(
        [
            new KnowledgeComponentRecord("table", "cts_invoice", "Invoice", null,
                """{"logicalName":"cts_invoice","columns":[{"logicalName":"cts_delay","type":"IntegerType"},{"logicalName":"cts_name","type":"StringType"}]}"""),
            new KnowledgeComponentRecord("table", "account", "Account", null,
                """{"logicalName":"account","columns":[{"logicalName":"name","type":"StringType"}]}"""),
            new KnowledgeComponentRecord("view", "Overdue invoices", "Overdue invoices", "cts_invoice",
                """{"name":"Overdue invoices","fetchXml":"<fetch><entity name='cts_invoice'><attribute name='cts_delay'/></entity></fetch>"}"""),
            new KnowledgeComponentRecord("view", "All invoices", "All invoices", "cts_invoice",
                """{"name":"All invoices","fetchXml":"<fetch><entity name='cts_invoice'><attribute name='cts_name'/></entity></fetch>"}"""),
            new KnowledgeComponentRecord("view", "Active accounts", "Active accounts", "account",
                """{"name":"Active accounts","fetchXml":"<fetch><entity name='account'><attribute name='name'/></entity></fetch>"}"""),
            new KnowledgeComponentRecord("form", "Invoice main", "Invoice main", "cts_invoice",
                """{"name":"Invoice main","formXml":"<form><control id='cts_delay'/></form>"}"""),
            new KnowledgeComponentRecord("solution", "FIX_CTS_4521_delai_relance", "FIX 4521", null,
                """{"uniqueName":"FIX_CTS_4521_delai_relance","publisher":"acmepub"}"""),
            new KnowledgeComponentRecord("pluginstep", "AccountUpdatePlugin: Update of account", null, null,
                """{"name":"AccountUpdatePlugin: Update of account","message":"Update"}"""),
            new KnowledgeComponentRecord("flow", "Invoice reminder", null, "cts_invoice",
                """{"name":"Invoice reminder","state":"activated"}"""),
        ]);
    }

    public async Task DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    private async Task<IReadOnlyList<KnowledgeSearchHit>> TimedSearchAsync(KnowledgeSearchQuery query)
    {
        var stopwatch = Stopwatch.StartNew();
        var hits = await _store!.SearchAsync(query);
        stopwatch.Stop();
        stopwatch.ElapsedMilliseconds.Should().BeLessThan(500, "acceptance criterion: < 500 ms per query");
        return hits;
    }

    [Fact]
    public async Task The_ten_reference_queries_return_the_expected_results()
    {
        // 1. Exact table by logical name.
        (await TimedSearchAsync(new KnowledgeSearchQuery(Text: "cts_invoice", ComponentType: "table")))
            .Should().ContainSingle().Which.Name.Should().Be("cts_invoice");

        // 2. Partial name across kinds.
        (await TimedSearchAsync(new KnowledgeSearchQuery(Text: "invoice")))
            .Select(h => h.ComponentType).Distinct()
            .Should().Contain(["table", "view", "form", "flow"]);

        // 3. Type filter alone: every view.
        (await TimedSearchAsync(new KnowledgeSearchQuery(ComponentType: "view")))
            .Should().HaveCount(3);

        // 4. Views of one table.
        (await TimedSearchAsync(new KnowledgeSearchQuery(ComponentType: "view", ParentTable: "cts_invoice")))
            .Should().HaveCount(2);

        // 5. Cross query: views referencing the column cts_delay.
        (await TimedSearchAsync(new KnowledgeSearchQuery(Text: "cts_delay", ComponentType: "view")))
            .Should().ContainSingle().Which.Name.Should().Be("Overdue invoices");

        // 6. Cross query: forms referencing the column cts_delay.
        (await TimedSearchAsync(new KnowledgeSearchQuery(Text: "cts_delay", ComponentType: "form")))
            .Should().ContainSingle().Which.Name.Should().Be("Invoice main");

        // 7. Solution by fragment of its unique name.
        (await TimedSearchAsync(new KnowledgeSearchQuery(Text: "4521", ComponentType: "solution")))
            .Should().ContainSingle().Which.Name.Should().Be("FIX_CTS_4521_delai_relance");

        // 8. Plugin steps on the Update message.
        (await TimedSearchAsync(new KnowledgeSearchQuery(Text: "Update", ComponentType: "pluginstep")))
            .Should().ContainSingle();

        // 9. Full-text word query (payload, not the name).
        (await TimedSearchAsync(new KnowledgeSearchQuery(Text: "acmepub")))
            .Should().ContainSingle().Which.ComponentType.Should().Be("solution");

        // 10. Everything referencing cts_delay, any kind (impact analysis).
        (await TimedSearchAsync(new KnowledgeSearchQuery(Text: "cts_delay")))
            .Select(h => h.ComponentType).Distinct()
            .Should().BeEquivalentTo(["table", "view", "form"]);
    }

    [Fact]
    public async Task Component_definition_is_returned_with_disambiguation()
    {
        var stopwatch = Stopwatch.StartNew();
        var table = await _store!.GetComponentDefinitionAsync("table", "cts_invoice");
        stopwatch.Stop();

        table.Should().Contain("cts_delay");
        stopwatch.ElapsedMilliseconds.Should().BeLessThan(500);

        (await _store.GetComponentDefinitionAsync("view", "Overdue invoices", "cts_invoice"))
            .Should().Contain("fetchXml");
        (await _store.GetComponentDefinitionAsync("table", "ghost_table")).Should().BeNull();
    }
}
