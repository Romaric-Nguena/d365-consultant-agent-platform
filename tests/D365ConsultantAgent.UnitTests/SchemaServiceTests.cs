using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class SchemaServiceTests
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

    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public record AddCall(string Solution, int Type, Guid Id, bool AddRequired, bool NoSubcomponents);

        public List<AddCall> Adds { get; } = [];

        public DataverseTableSpec? TableSpec { get; private set; }

        public DataverseColumnSpec? ColumnSpec { get; private set; }

        public DataverseRelationshipSpec? RelationshipSpec { get; private set; }

        public DataverseOptionSetSpec? OptionSetSpec { get; private set; }

        public Guid EntityId { get; } = Guid.NewGuid();

        public Guid PrimaryAttrId { get; } = Guid.NewGuid();

        public Guid ColumnId { get; } = Guid.NewGuid();

        public Guid RelationshipId { get; } = Guid.NewGuid();

        public Guid LookupId { get; } = Guid.NewGuid();

        public Guid OptionSetId { get; } = Guid.NewGuid();

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false));

        public override Task<DataverseTableCreation> CreateTableAsync(DataverseTableSpec spec, CancellationToken cancellationToken = default)
        {
            TableSpec = spec;
            return Task.FromResult(new DataverseTableCreation(EntityId, PrimaryAttrId, spec.SchemaName.ToLowerInvariant()));
        }

        public override Task<Guid> CreateColumnAsync(DataverseColumnSpec spec, CancellationToken cancellationToken = default)
        {
            ColumnSpec = spec;
            return Task.FromResult(ColumnId);
        }

        public override Task<DataverseRelationshipCreation> CreateOneToManyRelationshipAsync(DataverseRelationshipSpec spec, CancellationToken cancellationToken = default)
        {
            RelationshipSpec = spec;
            return Task.FromResult(new DataverseRelationshipCreation(RelationshipId, LookupId));
        }

        public override Task<Guid> CreateGlobalOptionSetAsync(DataverseOptionSetSpec spec, CancellationToken cancellationToken = default)
        {
            OptionSetSpec = spec;
            return Task.FromResult(OptionSetId);
        }

        public override Task AddSolutionComponentAsync(string solutionUniqueName, int componentType, Guid componentId, bool addRequiredComponents, bool doNotIncludeSubcomponents, CancellationToken cancellationToken = default)
        {
            Adds.Add(new AddCall(solutionUniqueName, componentType, componentId, addRequiredComponents, doNotIncludeSubcomponents));
            return Task.CompletedTask;
        }

        public DataverseTableUpdateSpec? TableUpdate { get; private set; }

        public DataverseColumnUpdateSpec? ColumnUpdate { get; private set; }

        public DataverseOptionSetUpdateSpec? OptionSetUpdate { get; private set; }

        public Guid UpdatedTableId { get; } = Guid.NewGuid();

        public Guid UpdatedColumnId { get; } = Guid.NewGuid();

        public Guid UpdatedOptionSetId { get; } = Guid.NewGuid();

        public override Task<Guid> UpdateTableAsync(DataverseTableUpdateSpec spec, CancellationToken cancellationToken = default)
        {
            TableUpdate = spec;
            return Task.FromResult(UpdatedTableId);
        }

        public override Task<Guid> UpdateColumnAsync(DataverseColumnUpdateSpec spec, CancellationToken cancellationToken = default)
        {
            ColumnUpdate = spec;
            return Task.FromResult(UpdatedColumnId);
        }

        public override Task<Guid> UpdateGlobalOptionSetAsync(DataverseOptionSetUpdateSpec spec, CancellationToken cancellationToken = default)
        {
            OptionSetUpdate = spec;
            return Task.FromResult(UpdatedOptionSetId);
        }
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
            Task.FromResult<IReadOnlyList<ActionLogEntry>>([]);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class FakeUsage : IUsageRecorder
    {
        public List<string?> Metadata { get; } = [];

        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default)
        {
            Metadata.Add(m);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProfiles : IClientProfileRepository
    {
        public string? NamingConventionsJson { get; set; }

        public Task<ClientProfile?> GetAsync(CancellationToken ct = default) =>
            Task.FromResult<ClientProfile?>(NamingConventionsJson is null
                ? null
                : new ClientProfile { Name = "Test", NamingConventionsJson = NamingConventionsJson });

        public Task<ClientProfile> UpsertAsync(ClientProfile p, CancellationToken ct = default) => Task.FromResult(p);
    }

    private readonly FakeRuns _runs = new();
    private readonly FakeGateway _gateway = new();
    private readonly FakeJournal _journal = new();
    private readonly FakeUsage _usage = new();
    private readonly FakeProfiles _profiles = new();

    private SchemaService CreateService() => new(_runs, _gateway, _journal, _usage, _profiles);

    private Run ArrangeRunWithFix()
    {
        var run = new Run { WorkItemId = "WI-1001", FixSolutionUniqueName = "FIX_CTS_WI1001_delai_relance" };
        _runs.Run = run;
        return run;
    }

    [Fact]
    public async Task Create_table_adds_the_complete_new_table_to_the_fix()
    {
        var run = ArrangeRunWithFix();

        var result = await CreateService().CreateTableAsync(run.Id, new CreateTableInput("cts_invoice", "Invoice"));

        _gateway.TableSpec!.PrimaryNameSchemaName.Should().Be("cts_name", "the primary name defaults to <prefix>_name");
        var add = _gateway.Adds.Should().ContainSingle().Subject;
        add.Type.Should().Be(1);
        add.Id.Should().Be(_gateway.EntityId);
        add.NoSubcomponents.Should().BeFalse(
            "a table created by the run joins the FIX complete — segmented, the platform reports " +
            "a missing dependency on the Active layer and the FIX would not import (F-204); " +
            "I4 segmentation applies to existing tables");
        result.ComponentsAddedToFix.Should().ContainSingle().Which.Should().Be("table:cts_invoice");
        _journal.Entries.Should().ContainSingle(e => e.ToolName == "create_table" && e.Outcome == ActionOutcome.Success);
        _usage.Metadata.Should().ContainSingle().Which.Should().Contain("success");
    }

    [Fact]
    public async Task Create_table_ownership_defaults_to_user_or_team_and_honours_organization()
    {
        var run = ArrangeRunWithFix();
        var service = CreateService();

        await service.CreateTableAsync(run.Id, new CreateTableInput("cts_invoice", "Invoice"));
        _gateway.TableSpec!.Ownership.Should().Be("user_or_team");

        await service.CreateTableAsync(run.Id, new CreateTableInput("cts_config", "Config", Ownership: "Organization"));
        _gateway.TableSpec!.Ownership.Should().Be("organization");

        var invalid = () => service.CreateTableAsync(run.Id, new CreateTableInput("cts_bad", "Bad", Ownership: "team_only"));
        (await invalid.Should().ThrowAsync<ArgumentException>()).WithMessage("*user_or_team, organization*");
    }

    [Theory]
    [InlineData("invoice")] // no prefix at all
    [InlineData("xyz_invoice")] // wrong prefix
    public async Task Non_compliant_prefix_is_refused_and_journaled(string schemaName)
    {
        var run = ArrangeRunWithFix();

        var act = () => CreateService().CreateTableAsync(run.Id, new CreateTableInput(schemaName, "Invoice"));

        (await act.Should().ThrowAsync<PrefixViolationException>())
            .Which.ExpectedPrefix.Should().Be("cts");
        _gateway.TableSpec.Should().BeNull("nothing must be created on refusal");
        _journal.Entries.Should().ContainSingle(e => e.Outcome == ActionOutcome.Refused);
        _usage.Metadata.Should().ContainSingle().Which.Should().Contain("refused");
    }

    [Fact]
    public async Task Create_column_validates_prefix_and_type_then_joins_the_fix()
    {
        var run = ArrangeRunWithFix();
        var service = CreateService();

        var badType = () => service.CreateColumnAsync(run.Id, new CreateColumnInput("cts_invoice", "cts_delay", "Delay", "geolocation"));
        await badType.Should().ThrowAsync<ArgumentException>();

        var badPrefix = () => service.CreateColumnAsync(run.Id, new CreateColumnInput("cts_invoice", "new_delay", "Delay", "integer"));
        await badPrefix.Should().ThrowAsync<PrefixViolationException>();

        var result = await service.CreateColumnAsync(run.Id, new CreateColumnInput("CTS_Invoice", "cts_delayint", "Delay", "integer"));
        _gateway.ColumnSpec!.TableLogicalName.Should().Be("cts_invoice", "logical names are lowercase");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 2 && a.Id == _gateway.ColumnId);
        result.SchemaName.Should().Be("cts_delayint");
    }

    [Theory]
    [InlineData("integer", "cts_delayint", true)]
    [InlineData("integer", "cts_delay", false)]
    [InlineData("decimal", "cts_ratedec", true)]
    [InlineData("decimal", "cts_rate", false)]
    [InlineData("datetime", "cts_contractenddate", true)]
    [InlineData("date", "cts_start", false)]
    [InlineData("boolean", "cts_isvalid", true)]
    [InlineData("boolean", "cts_validflag", false)]
    [InlineData("choice", "cts_testchoicecode", true)]
    [InlineData("choice", "cts_status", false)]
    [InlineData("text", "cts_description", true)]
    [InlineData("text", "cts_barcodeint", false)]
    [InlineData("text", "cts_Description", false)]
    [InlineData("multiline", "cts_comment", true)]
    // #122 : la regle `<prefix>_<name>currency` existait dans la table de nommage bien avant que le
    // type soit creable. Elle s'applique donc sans amendement, le type servant de cle.
    [InlineData("currency", "cts_capcurrency", true)]
    [InlineData("currency", "cts_cap", false)]
    [InlineData("currency", "cts_capdec", false)]
    public async Task Column_naming_convention_by_type_is_enforced(string type, string schemaName, bool accepted)
    {
        var run = ArrangeRunWithFix();

        var act = () => CreateService().CreateColumnAsync(run.Id,
            new CreateColumnInput("cts_invoice", schemaName, "Field", type, GlobalOptionSetName: type == "choice" ? "cts_set" : null));

        if (accepted)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            (await act.Should().ThrowAsync<NamingViolationException>())
                .Which.Message.Should().Contain("naming convention").And.Contain("docs/ARCHITECTURE.md");
            _gateway.ColumnSpec.Should().BeNull("nothing must be created on refusal");
        }
    }

    [Fact]
    public async Task Un_montant_se_cree_en_currency_et_le_type_voyage_jusqu_a_la_plateforme()
    {
        // #122, ticket 204 du 21/08 : le plafond devait etre compare a un montant de type Money et
        // rien ne permettait d'en creer un. Le contournement — un decimal nu — ne porte aucune
        // devise : la comparaison n'est juste que tant que tout le monde saisit dans la meme.
        var run = ArrangeRunWithFix();

        var result = await CreateService().CreateColumnAsync(run.Id,
            new CreateColumnInput("cts_invoice", "cts_capcurrency", "Cap Amount", "currency", Required: true));

        _gateway.ColumnSpec!.Type.Should().Be("currency", "le type doit atteindre la passerelle tel quel");
        _gateway.ColumnSpec.Required.Should().BeTrue();
        result.SchemaName.Should().Be("cts_capcurrency");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 2, "la colonne rejoint le FIX, segmentee");
    }

    [Fact]
    public async Task Un_type_de_colonne_inconnu_est_refuse_en_listant_ceux_qui_existent()
    {
        // Le refus doit enseigner : sans la liste, un agent qui a demande « money » n'a aucun moyen
        // de deviner que le type s'appelle « currency ».
        var run = ArrangeRunWithFix();

        var act = () => CreateService().CreateColumnAsync(run.Id,
            new CreateColumnInput("cts_invoice", "cts_capcurrency", "Cap", "money"));

        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("money").And.Contain("currency");
    }

    [Fact]
    public async Task Esn_defaults_apply_and_the_client_profile_overrides_them()
    {
        var run = ArrangeRunWithFix();
        var esn = new EsnProfileOptions { NamingConventionsJson = """{"columnPatterns":{"integer":"^[a-z0-9]*num$"}}""" };

        // ESN layer alone: the ESN motif replaces the product default (3-level model, #12).
        var esnService = new SchemaService(_runs, _gateway, _journal, _usage, _profiles, esn);
        await esnService.CreateColumnAsync(run.Id, new CreateColumnInput("cts_invoice", "cts_delaynum", "Delay", "integer"));
        var esnRefused = () => esnService.CreateColumnAsync(run.Id, new CreateColumnInput("cts_invoice", "cts_delayint", "Delay", "integer"));
        await esnRefused.Should().ThrowAsync<NamingViolationException>();

        // Client layer wins over the ESN layer.
        _profiles.NamingConventionsJson = """{"columnPatterns":{"integer":"^[a-z0-9]*nbr$"}}""";
        var layered = new SchemaService(_runs, _gateway, _journal, _usage, _profiles, esn);
        await layered.CreateColumnAsync(run.Id, new CreateColumnInput("cts_invoice", "cts_delaynbr", "Delay", "integer"));
        var clientRefused = () => layered.CreateColumnAsync(run.Id, new CreateColumnInput("cts_invoice", "cts_delaynum", "Delay", "integer"));
        await clientRefused.Should().ThrowAsync<NamingViolationException>();
    }

    [Fact]
    public async Task Client_profile_column_patterns_override_the_product_defaults()
    {
        var run = ArrangeRunWithFix();
        _profiles.NamingConventionsJson = """{"columnPatterns":{"integer":"^[a-z0-9]*nbr$"}}""";
        var service = CreateService();

        await service.CreateColumnAsync(run.Id, new CreateColumnInput("cts_invoice", "cts_delaynbr", "Delay", "integer"));
        _gateway.ColumnSpec!.SchemaName.Should().Be("cts_delaynbr");

        var refused = () => service.CreateColumnAsync(run.Id, new CreateColumnInput("cts_invoice", "cts_delayint", "Delay", "integer"));
        (await refused.Should().ThrowAsync<NamingViolationException>())
            .Which.Message.Should().Contain("nbr", "the refusal names the client pattern");
    }

    [Fact]
    public async Task Create_relationship_adds_relationship_and_lookup_to_the_fix()
    {
        var run = ArrangeRunWithFix();

        var badLookup = () => CreateService().CreateRelationshipAsync(run.Id,
            new CreateRelationshipInput("cts_account_invoice", "account", "cts_invoice", "wrong_accountid", "Account"));
        await badLookup.Should().ThrowAsync<PrefixViolationException>();

        // F-204b: omitted schema name → generated from [prefix]_[parent]_1toN_[child]_[key].
        var result = await CreateService().CreateRelationshipAsync(run.Id,
            new CreateRelationshipInput(null, "Account", "cts_invoice", "cts_accountid", "Account"));

        result.SchemaName.Should().Be("cts_account_1toN_invoice_accountid");
        _gateway.RelationshipSpec!.ReferencedTable.Should().Be("account");
        _gateway.RelationshipSpec.SchemaName.Should().Be("cts_account_1toN_invoice_accountid");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 10 && a.Id == _gateway.RelationshipId);
        _gateway.Adds.Should().ContainSingle(a => a.Type == 2 && a.Id == _gateway.LookupId);
        result.ComponentsAddedToFix.Should().HaveCount(2);
    }

    [Fact]
    public async Task Create_relationship_refuses_a_name_that_deviates_from_the_motif()
    {
        var run = ArrangeRunWithFix();

        var act = () => CreateService().CreateRelationshipAsync(run.Id,
            new CreateRelationshipInput("cts_account_invoice", "account", "cts_invoice", "cts_accountid", "Account"));

        (await act.Should().ThrowAsync<NamingViolationException>())
            .Which.Message.Should().Contain("cts_account_1toN_invoice_accountid",
                "the refusal names the conforming relationship name");
        _gateway.RelationshipSpec.Should().BeNull("nothing must be created on refusal");
    }

    [Fact]
    public async Task Create_optionset_requires_options_and_joins_the_fix()
    {
        var run = ArrangeRunWithFix();

        var empty = () => CreateService().CreateOptionSetAsync(run.Id, new CreateOptionSetInput("cts_status", "Status", []));
        await empty.Should().ThrowAsync<ArgumentException>();

        await CreateService().CreateOptionSetAsync(run.Id, new CreateOptionSetInput("cts_status", "Status", ["Open", "Closed"]));

        _gateway.OptionSetSpec!.Options.Should().ContainInOrder("Open", "Closed");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 9 && a.Id == _gateway.OptionSetId);
    }

    [Fact]
    public async Task Update_column_accepts_legacy_prefixes_and_joins_the_fix()
    {
        var run = ArrangeRunWithFix();

        // Legacy prefix (new_) is fine on updates — TMA reality.
        var result = await CreateService().UpdateColumnAsync(run.Id,
            new UpdateColumnInput("New_Invoice", "new_delay", DisplayName: "Delay (days)"));

        _gateway.ColumnUpdate!.TableLogicalName.Should().Be("new_invoice");
        _gateway.ColumnUpdate.DisplayName.Should().Be("Delay (days)");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 2 && a.Id == _gateway.UpdatedColumnId);
        result.Operation.Should().Be("update_column");
        _journal.Entries.Should().ContainSingle(e => e.ToolName == "update_column" && e.Outcome == ActionOutcome.Success);
    }

    [Fact]
    public async Task Update_table_requires_at_least_one_change()
    {
        var run = ArrangeRunWithFix();

        var empty = () => CreateService().UpdateTableAsync(run.Id, new UpdateTableInput("cts_invoice"));
        await empty.Should().ThrowAsync<ArgumentException>();

        var result = await CreateService().UpdateTableAsync(run.Id,
            new UpdateTableInput("cts_invoice", DisplayName: "Customer Invoice"));

        _gateway.TableUpdate!.DisplayName.Should().Be("Customer Invoice");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 1 && a.Id == _gateway.UpdatedTableId)
            .Which.NoSubcomponents.Should().BeTrue("a modified table joins the FIX segmented (I4)");
        result.Operation.Should().Be("update_table");
    }

    [Fact]
    public async Task Update_optionset_validates_inputs_then_joins_the_fix()
    {
        var run = ArrangeRunWithFix();
        var service = CreateService();

        var empty = () => service.UpdateOptionSetAsync(run.Id, new UpdateOptionSetInput("cts_status"));
        await empty.Should().ThrowAsync<ArgumentException>();

        var halfRelabel = () => service.UpdateOptionSetAsync(run.Id,
            new UpdateOptionSetInput("cts_status", RelabelValue: 75123000));
        await halfRelabel.Should().ThrowAsync<ArgumentException>();

        var result = await service.UpdateOptionSetAsync(run.Id,
            new UpdateOptionSetInput("CTS_Status", AddOptions: ["On hold"], RelabelValue: 75123000, RelabelLabel: "Opened"));

        _gateway.OptionSetUpdate!.Name.Should().Be("cts_status");
        _gateway.OptionSetUpdate.AddOptions.Should().ContainSingle().Which.Should().Be("On hold");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 9 && a.Id == _gateway.UpdatedOptionSetId);
        result.Operation.Should().Be("update_optionset");
    }

    [Fact]
    public async Task Run_without_fix_is_refused()
    {
        _runs.Run = new Run { WorkItemId = "WI-1002" };

        var act = () => CreateService().CreateTableAsync(_runs.Run.Id, new CreateTableInput("cts_invoice", "Invoice"));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("create_fix_solution first");
    }
}
