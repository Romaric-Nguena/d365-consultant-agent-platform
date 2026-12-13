using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class FixComponentServiceTests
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

        public List<(string Solution, int Type, Guid Id)> Removes { get; } = [];

        public List<DataverseDependency> MissingDependencies { get; } = [];

        /// <summary>Simule la panne transitoire du run 1275f7b3 : l'écriture part, puis l'appel échoue.</summary>
        public Exception? FailAfterAdd { get; set; }

        public override Task AddSolutionComponentAsync(string solutionUniqueName, int componentType, Guid componentId, bool addRequiredComponents, bool doNotIncludeSubcomponents, CancellationToken cancellationToken = default)
        {
            Adds.Add(new AddCall(solutionUniqueName, componentType, componentId, addRequiredComponents, doNotIncludeSubcomponents));
            return FailAfterAdd is null ? Task.CompletedTask : Task.FromException(FailAfterAdd);
        }

        public override Task RemoveSolutionComponentAsync(string solutionUniqueName, int componentType, Guid componentId, CancellationToken cancellationToken = default)
        {
            Removes.Add((solutionUniqueName, componentType, componentId));
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<DataverseDependency>> RetrieveMissingDependenciesAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DataverseDependency>>(MissingDependencies);
    }

    private sealed class FakeJournal : IActionLogStore
    {
        public List<ActionLogEntry> Entries { get; } = [];

        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default)
        {
            // Le vrai magasin honore l'annulation (EF Core le fait) : ce faux doit en faire autant,
            // sinon un test qui passe un jeton déjà annulé ne prouverait rien de #126.
            ct.ThrowIfCancellationRequested();
            Entries.Add(e);
            return Task.FromResult(e);
        }

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>(Entries);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class FakeUsage : IUsageRecorder
    {
        public int Count { get; private set; }

        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Count++;
            return Task.CompletedTask;
        }
    }

    private readonly FakeRuns _runs = new();
    private readonly FakeGateway _gateway = new();
    private readonly FakeJournal _journal = new();
    private readonly FakeUsage _usage = new();

    private FixComponentService CreateService() => new(_runs, _gateway, _journal, _usage);

    private Run ArrangeRunWithFix()
    {
        var run = new Run { WorkItemId = "WI-1001", FixSolutionUniqueName = "FIX_CTS_WI1001_delai_relance" };
        _runs.Run = run;
        return run;
    }

    /// <summary>
    /// Declare qu'un composant a ete cree PAR CE RUN (ADR-017). C'est ce que fait tout tool
    /// d'ecriture en consignant son <c>MetadataId</c> ; la classification des dependances s'appuie
    /// dessus pour distinguer un defaut d'empaquetage d'une simple reference a l'existant.
    /// </summary>
    private void ArrangeTouchedByRun(Run run, Guid componentId) =>
        _journal.Entries.Add(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "create_column",
            Outcome = ActionOutcome.Success,
            PayloadJson = "{\"MetadataId\":\"" + componentId + "\"}",
        });

[Fact]
    public async Task A_component_reported_as_required_by_itself_never_blocks_the_export()
    {
        // Trouve le 29/07/2026 en jouant T2 sur l'environnement reel. La plateforme rapportait la
        // table comme requise PAR ELLE-MEME. Aucun geste ne satisfait une telle ligne : je l'ai
        // ajoutee a la FIX, elle est restee. Et elle n'empechait rien — l'export de cette meme FIX
        // a REUSSI pendant qu'`exportReady` disait false.
        //
        // La compter comme bloquante fabriquait un verrou qu'aucune action n'ouvre : un agent qui
        // suit la remediation documentee boucle, puis renonce a une livraison qui etait prete.
        var run = ArrangeRunWithFix();
        var tableId = Guid.NewGuid();
        _gateway.MissingDependencies.Add(new DataverseDependency(1, tableId, 1, tableId));

        var report = await CreateService().CheckMissingDependenciesAsync(run.Id);

        report.ExportReady.Should().BeTrue("aucune action ne peut satisfaire cette ligne, et l'export passe");
        report.Missing.Should().BeEmpty();
        report.SelfReferencing.Should().ContainSingle()
            .Which.RequiredComponentId.Should().Be(tableId, "on la remonte quand meme : masquer la sortie de la plateforme serait un autre piege");
    }

    [Fact]
    public async Task A_real_blocker_still_blocks_even_alongside_a_self_reference()
    {
        // La correction ne doit pas desserrer la garde : un vrai manquant reste bloquant.
        var run = ArrangeRunWithFix();
        var tableId = Guid.NewGuid();
        var colonneCreee = Guid.NewGuid();
        ArrangeTouchedByRun(run, colonneCreee);
        _gateway.MissingDependencies.Add(new DataverseDependency(1, tableId, 1, tableId));
        _gateway.MissingDependencies.Add(new DataverseDependency(2, colonneCreee, 26, Guid.NewGuid()));

        var report = await CreateService().CheckMissingDependenciesAsync(run.Id);

        report.ExportReady.Should().BeFalse();
        report.Missing.Should().ContainSingle();
        report.SelfReferencing.Should().ContainSingle();
    }

    [Fact]
    public async Task Table_add_is_always_segmented_and_never_pulls_bulk_dependencies()
    {
        var run = ArrangeRunWithFix();
        var componentId = Guid.NewGuid();

        var result = await CreateService().AddComponentAsync(run.Id, "table", componentId);

        var call = _gateway.Adds.Should().ContainSingle().Subject;
        call.NoSubcomponents.Should().BeTrue("invariant I4: never a whole table");
        call.AddRequired.Should().BeFalse("dependencies are added explicitly, not in bulk");
        call.Solution.Should().Be("FIX_CTS_WI1001_delai_relance");
        result.Operation.Should().Be("add");
        _journal.Entries.Should().ContainSingle(e => e.ToolName == "add_component_segmented");
        _usage.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_write_that_fails_after_being_sent_is_still_journaled_as_uncertain()
    {
        // Run 1275f7b3: a column reached Dataverse, the call then failed transiently, and because
        // only successes and coded refusals were journaled the audit trail claimed it never
        // happened. An untracked change in a client environment is the worst outcome in a TMA —
        // so the journal records the failure AND admits it cannot tell whether the write landed.
        var run = ArrangeRunWithFix();
        _gateway.FailAfterAdd = new TimeoutException("the operation has timed out");

        var act = () => CreateService().AddComponentAsync(run.Id, "table", Guid.NewGuid());

        await act.Should().ThrowAsync<TimeoutException>("the caller must still see the failure");
        var entry = _journal.Entries.Should().ContainSingle().Subject;
        entry.ToolName.Should().Be("add_component_segmented");
        entry.Outcome.Should().Be(ActionOutcome.Error);
        entry.PayloadJson.Should().Contain("\"applied\":\"unknown\"",
            "claiming the write did not happen would be a lie — we do not know");
        _usage.Count.Should().Be(1, "a call that reached Dataverse is billed like any other");
    }

    [Fact]
    public async Task Une_table_creee_par_CE_run_rejoint_la_FIX_avec_ses_sous_composants()
    {
        // #132 — vécu le 22/08 sur le ticket 209. `create_table` avait expiré, l'agent a donc
        // réajouté la table pour lever le doute sur son appartenance à la FIX. Ce faisant il l'a
        // rétrogradée de complète à segmentée : la solution livrée portait la table SANS ses
        // formulaires ni ses vues, et n'était donc pas importable ailleurs.
        //
        // Segmenter est juste pour la table d'un client — on n'embarque pas son modèle. C'est faux
        // pour la nôtre, dont les sous-composants sont le travail du ticket. Le journal tranche.
        var run = ArrangeRunWithFix();
        var table = Guid.NewGuid();

        _journal.Entries.Add(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "create_table",
            Outcome = ActionOutcome.Success,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(
                new SchemaOperationResult("create_table", "FIX", "cts_dossier", table, [])),
        });

        var result = await CreateService().AddComponentAsync(run.Id, "table", table);

        var call = _gateway.Adds.Should().ContainSingle().Subject;
        call.NoSubcomponents.Should().BeFalse(
            "ses formulaires et ses vues viennent d'être créés par ce ticket : ils partent avec elle");
        result.Operation.Should().Be("add-complete", "le consultant doit savoir laquelle des deux a eu lieu");
    }

    [Fact]
    public async Task La_reponse_EXPLICITE_l_emporte_quand_le_journal_ne_peut_pas_trancher()
    {
        // #138, vécu le 22/08 sur le ticket 209. Le `create_table` de cette table avait expiré côté
        // client : il a donc journalisé un ÉCHEC, sans identifiant de métadonnée. Plus rien ne
        // rattachait la table à ce run, et le correctif #132 — qui interroge le journal — ne pouvait
        // pas la reconnaître. Autrement dit, il ne savait pas voir le scénario qui l'avait causé.
        //
        // Sans cette sortie, la solution restait amputée de ses formulaires et de ses vues, et aucun
        // outil ne permettait de la réparer.
        var run = ArrangeRunWithFix();
        var table = Guid.NewGuid();

        _journal.Entries.Add(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "create_table",
            Outcome = ActionOutcome.Error,
            PayloadJson = """{"error":"TaskCanceledException","applied":"unknown"}""",
        });

        var result = await CreateService().AddComponentAsync(run.Id, "table", table, includeSubcomponents: true);

        _gateway.Adds.Should().ContainSingle().Which.NoSubcomponents.Should().BeFalse();
        result.Operation.Should().Be("add-complete");
    }

    [Fact]
    public async Task Un_false_explicite_segmente_meme_si_le_journal_dit_le_contraire()
    {
        // La sortie va dans les DEUX sens : elle sert aussi à corriger un cas où le journal
        // conclurait à tort. Segmenter reste le geste sûr, il doit rester atteignable.
        var run = ArrangeRunWithFix();
        var table = Guid.NewGuid();

        _journal.Entries.Add(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "create_table",
            Outcome = ActionOutcome.Success,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(
                new SchemaOperationResult("create_table", "FIX", "cts_dossier", table, [])),
        });

        var result = await CreateService().AddComponentAsync(run.Id, "table", table, includeSubcomponents: false);

        _gateway.Adds.Should().ContainSingle().Which.NoSubcomponents.Should().BeTrue();
        result.Operation.Should().Be("add");
    }

    [Fact]
    public async Task Une_table_du_CLIENT_reste_segmentee()
    {
        // Le pendant, et c'est l'invariant I4 : rien dans le journal ne dit que ce run l'a créée,
        // donc elle préexiste. L'embarquer complète tirerait le modèle du client dans la FIX.
        var run = ArrangeRunWithFix();

        var result = await CreateService().AddComponentAsync(run.Id, "table", Guid.NewGuid());

        _gateway.Adds.Should().ContainSingle().Which.NoSubcomponents.Should().BeTrue("invariant I4");
        result.Operation.Should().Be("add");
    }

    [Fact]
    public async Task A_caller_that_gives_up_mid_write_is_still_journaled()
    {
        // #126, run 13f8df23 du 21/08/2026 : `create_table` a expiré CÔTÉ CLIENT après que
        // l'écriture Dataverse eut abouti. Le jeton de la requête était annulé, le filtre
        // `when (ex is not OperationCanceledException)` écartait ce cas, et le journal n'a
        // simplement rien reçu — ni succès, ni échec. C'est le trou que le correctif de 1275f7b3
        // devait fermer, resté ouvert pour sa cause la plus fréquente.
        var run = ArrangeRunWithFix();
        using var abandon = new CancellationTokenSource();
        _gateway.FailAfterAdd = new OperationCanceledException("the caller hung up", abandon.Token);
        abandon.Cancel();

        var act = () => CreateService().AddComponentAsync(run.Id, "table", Guid.NewGuid(), null, abandon.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("the caller still sees what happened");

        // Le jeton de la requête est annulé : si l'écriture d'audit l'utilisait, elle échouerait
        // ici — c'est précisément ce que le faux magasin vérifie.
        var entry = _journal.Entries.Should().ContainSingle(
            "an abandoned write must leave a trace, or the environment carries an untracked change").Subject;
        entry.ToolName.Should().Be("add_component_segmented");
        entry.Outcome.Should().Be(ActionOutcome.Error);
        entry.PayloadJson.Should().Contain("\"applied\":\"unknown\"",
            "we cannot tell whether the write landed, and pretending otherwise would be a lie");
        entry.PayloadJson.Should().Contain("gave up",
            "the note must name the cause: the tool never reported, so nothing else will say it");
        _usage.Count.Should().Be(1, "a call that reached Dataverse is billed like any other");
    }

    [Fact]
    public async Task Non_entity_add_does_not_carry_the_entity_only_segmentation_flag()
    {
        var run = ArrangeRunWithFix();

        await CreateService().AddComponentAsync(run.Id, "column", Guid.NewGuid());

        var call = _gateway.Adds.Should().ContainSingle().Subject;
        call.NoSubcomponents.Should().BeFalse("the platform rejects the flag on non-entity roots");
        call.AddRequired.Should().BeFalse();
    }

    [Fact]
    public async Task Remove_targets_the_container_and_is_journaled()
    {
        var run = ArrangeRunWithFix();
        var componentId = Guid.NewGuid();

        var result = await CreateService().RemoveComponentAsync(run.Id, "view", componentId);

        _gateway.Removes.Should().ContainSingle().Which.Type.Should().Be(26);
        result.Operation.Should().Be("remove");
        _journal.Entries.Should().ContainSingle(e => e.ToolName == "remove_component");
    }

    [Fact]
    public async Task Run_without_fix_solution_is_refused()
    {
        _runs.Run = new Run { WorkItemId = "WI-1002" };

        var act = () => CreateService().AddComponentAsync(_runs.Run.Id, "column", Guid.NewGuid());

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("create_fix_solution first");
        _gateway.Adds.Should().BeEmpty();
    }

    [Fact]
    public async Task Unsupported_component_type_is_refused_before_any_call()
    {
        var run = ArrangeRunWithFix();

        var act = () => CreateService().AddComponentAsync(run.Id, "plugin", Guid.NewGuid());

        await act.Should().ThrowAsync<ArgumentException>();
        _gateway.Adds.Should().BeEmpty();
    }

    [Fact]
    public async Task Missing_dependencies_are_reported_with_readable_type_names()
    {
        var run = ArrangeRunWithFix();
        var entityId = Guid.NewGuid();
        var viewId = Guid.NewGuid();
        ArrangeTouchedByRun(run, entityId);
        _gateway.MissingDependencies.Add(new DataverseDependency(1, entityId, 26, viewId));

        var report = await CreateService().CheckMissingDependenciesAsync(run.Id);

        report.ExportReady.Should().BeFalse();
        var missing = report.Missing.Should().ContainSingle().Subject;
        missing.RequiredComponentType.Should().Be("table");
        missing.DependentComponentType.Should().Be("view");
        missing.RequiredComponentId.Should().Be(entityId);
    }

    [Fact]
    public async Task Empty_dependency_report_means_export_ready()
    {
        var run = ArrangeRunWithFix();

        var report = await CreateService().CheckMissingDependenciesAsync(run.Id);

        report.ExportReady.Should().BeTrue();
        report.Missing.Should().BeEmpty();
        report.ProvidedByTarget.Should().BeEmpty();
    }

    [Fact]
    public async Task Dependencies_owned_by_a_managed_solution_do_not_block_the_export()
    {
        // Regression: a single Money column made Dataverse report the currency table, its base/rate
        // columns and their relationship. The gate treated them as gaps, so the only ways out were to
        // ship Microsoft components inside a client FIX or to drop the requirement. They ship with the
        // target — they are reported, not blocking.
        var run = ArrangeRunWithFix();
        var currencyTableId = Guid.NewGuid();
        var moneyColumnId = Guid.NewGuid();
        _gateway.MissingDependencies.Add(new DataverseDependency(
            1, currencyTableId, 2, moneyColumnId, "Common Data Services Default Solution", RequiredComponentIsManaged: true));

        var report = await CreateService().CheckMissingDependenciesAsync(run.Id);

        report.ExportReady.Should().BeTrue();
        report.Missing.Should().BeEmpty();
        var provided = report.ProvidedByTarget.Should().ContainSingle().Subject;
        provided.RequiredComponentId.Should().Be(currencyTableId);
        provided.ProvidedBySolution.Should().Be("Common Data Services Default Solution");
    }

    [Fact]
    public async Task A_client_component_still_blocks_even_when_platform_content_is_reported_alongside()
    {
        var run = ArrangeRunWithFix();
        var clientTableId = Guid.NewGuid();
        var viewId = Guid.NewGuid();
        ArrangeTouchedByRun(run, clientTableId);
        _gateway.MissingDependencies.Add(new DataverseDependency(
            1, Guid.NewGuid(), 2, Guid.NewGuid(), "System", RequiredComponentIsManaged: true));
        _gateway.MissingDependencies.Add(new DataverseDependency(1, clientTableId, 26, viewId));

        var report = await CreateService().CheckMissingDependenciesAsync(run.Id);

        report.ExportReady.Should().BeFalse();
        var missing = report.Missing.Should().ContainSingle().Subject;
        missing.RequiredComponentId.Should().Be(clientTableId);
        missing.ProvidedBySolution.Should().BeNull();
        report.ProvidedByTarget.Should().ContainSingle();
    }

    [Fact]
    public async Task An_unattributed_dependency_on_a_component_this_run_created_stays_blocking()
    {
        // Fail safe : proprietaire illisible => on ne s'autorise pas a supposer que la cible
        // possede le composant. ADR-017 (#53) a deplace la frontiere sans l'abaisser ici : ce qui
        // reste inflexible, c'est un composant CREE PAR CE RUN et oublie dans la FIX — un vrai
        // defaut d'empaquetage, que rien d'autre ne rattrapera.
        var run = ArrangeRunWithFix();
        var creeParCeRun = Guid.NewGuid();
        ArrangeTouchedByRun(run, creeParCeRun);
        _gateway.MissingDependencies.Add(new DataverseDependency(1, creeParCeRun, 26, Guid.NewGuid()));

        var report = await CreateService().CheckMissingDependenciesAsync(run.Id);

        report.ExportReady.Should().BeFalse();
        report.Missing.Should().ContainSingle();
    }

    [Fact]
    public async Task A_component_the_run_never_touched_is_reported_but_never_blocks()
    {
        // Le cas qui a coute un ticket le 30/07 : apres un patch_form, les autres colonnes du
        // formulaire etaient reclamees. Les ajouter aurait entraine la table liee, la relation de
        // calcul et un jeu d'options — tout le modele dans une FIX censee rester segmentee (I4).
        var run = ArrangeRunWithFix();
        _gateway.MissingDependencies.Add(new DataverseDependency(2, Guid.NewGuid(), 24, Guid.NewGuid()));

        var report = await CreateService().CheckMissingDependenciesAsync(run.Id);

        report.ExportReady.Should().BeTrue("referencer n'est pas modifier");
        report.Missing.Should().BeEmpty();
        report.Preexisting.Should().ContainSingle("signale pour information, jamais bloquant");
    }
}
