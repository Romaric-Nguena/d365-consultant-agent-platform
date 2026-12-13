using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp.Tools;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #148 — le journal d'un run se lit sans écrire, et #143bis — l'état ne se lit plus tout seul.
///
/// <para><b>Le défaut de départ.</b> Le 25/08/2026, une session voulait savoir ce qu'un run avait
/// réellement fait. Le seul chemin vers le journal était <c>generate_delivery_report</c>, une
/// <b>écriture</b> de livraison qui commite un rapport dans le dépôt du client. Elle a donc obtenu
/// son diagnostic comme effet de bord d'un artefact de livraison, sur un ticket déjà livré. Et le
/// rapport tronquait chaque charge utile en plein milieu d'un champ, laissant sans réponse la
/// question qui avait motivé la lecture.</para>
///
/// <para><b>Le défaut jumeau.</b> Le run 209 a exécuté toute sa livraison le 21/08 et affichait
/// encore <c>AwaitingG2</c> quatre jours plus tard, <c>updatedAtUtc</c> figé à l'horodatage de
/// <c>record_approval</c>. Une session en a conclu que le ticket n'avait jamais été livré. L'état
/// n'était pas faux — il n'existe pas d'état « livré, pas encore promu » — mais il ne disait pas ce
/// qu'il ne couvrait pas, et rien ne montrait les treize appels qui avaient suivi.</para>
/// </summary>
public class RunJournalToolTests
{
    private static readonly DateTime Approbation = new(2026, 8, 21, 23, 9, 19, DateTimeKind.Utc);

    private sealed class Runs(Run run) : IRunLifecycleService
    {
        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run?> GetAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<Run?>(r == run.Id ? run : null);

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class Journal(params ActionLogEntry[] entries) : IActionLogStore
    {
        public List<ActionLogEntry> Entries { get; } = [.. entries];

        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default)
        {
            Entries.Add(e);
            return Task.FromResult(e);
        }

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>(Entries);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private static ActionLogEntry Entree(string tool, DateTime quand, string payload, ActionOutcome issue = ActionOutcome.Success) =>
        new() { WorkItemId = "209", ToolName = tool, Outcome = issue, OccurredAtUtc = quand, PayloadJson = payload };

    private static Run RunLivre() => new()
    {
        WorkItemId = "209",
        Type = RunType.Evolution,
        State = RunState.AwaitingG2,
        CreatedAtUtc = Approbation.AddHours(-2),
        UpdatedAtUtc = Approbation,
    };

    /// <summary>La séquence réelle du 209 : l'approbation G2, puis tout ce qui a suivi.</summary>
    private static Journal JournalDu209() => new(
        Entree("record_approval", Approbation, "{\"gate\":\"g2\"}"),
        Entree("generate_delivery_report", Approbation.AddSeconds(11), "{\"ArtifactRef\":\"dev/209/delivery-report.md\"}"),
        Entree("create_pull_request", Approbation.AddSeconds(74), "{\"Id\":34,\"codeRepo\":null}"),
        Entree("update_work_item", Approbation.AddSeconds(132), "{\"State\":null}"),
        Entree("publish_customizations", Approbation.AddSeconds(187), "{\"PublishedWebResources\":1}"));

    private static RunTools Tools(Run run, Journal journal) => new(new Runs(run), journal);

    [Fact]
    public async Task Le_journal_se_lit_sans_ecrire_et_sans_planHash()
    {
        // La signature est la preuve : ni runId+planHash, ni copie de travail, ni commit.
        var run = RunLivre();
        var resultat = await Tools(run, JournalDu209()).GetRunJournalAsync(run.Id.ToString());

        resultat.TotalEntries.Should().Be(5);
        resultat.Entries.Should().HaveCount(5);
        resultat.WorkItemId.Should().Be("209");
    }

    [Fact]
    public async Task Les_entrees_sortent_dans_l_ordre_chronologique()
    {
        var run = RunLivre();
        var resultat = await Tools(run, JournalDu209()).GetRunJournalAsync(run.Id.ToString());

        resultat.Entries.Select(e => e.ToolName).Should().ContainInOrder(
            "record_approval", "generate_delivery_report", "create_pull_request",
            "update_work_item", "publish_customizations");
    }

    [Fact]
    public async Task La_charge_utile_est_rendue_entiere()
    {
        // C'est TOUT l'intérêt : le rapport de livraison tronquait chaque cellule en plein champ,
        // et c'est ce qui a empêché d'établir si commit_files portait un dépôt.
        var run = RunLivre();
        var resultat = await Tools(run, JournalDu209()).GetRunJournalAsync(run.Id.ToString());

        resultat.Entries.Single(e => e.ToolName == "create_pull_request")
            .PayloadJson.Should().Be("{\"Id\":34,\"codeRepo\":null}");
    }

    [Fact]
    public async Task La_limite_garde_les_plus_recentes_sans_casser_l_ordre()
    {
        var run = RunLivre();
        var resultat = await Tools(run, JournalDu209()).GetRunJournalAsync(run.Id.ToString(), limit: 2);

        resultat.TotalEntries.Should().Be(5, "le total dit toujours ce qu'on n'a pas rendu");
        resultat.ReturnedEntries.Should().Be(2);
        resultat.Entries.Select(e => e.ToolName).Should().ContainInOrder("update_work_item", "publish_customizations");
    }

    [Fact]
    public async Task Un_run_inconnu_est_refuse_clairement()
    {
        var run = RunLivre();
        var tools = Tools(run, JournalDu209());

        var acte = async () => await tools.GetRunJournalAsync(Guid.NewGuid().ToString());

        await acte.Should().ThrowAsync<ModelContextProtocol.McpException>()
            .WithMessage("*does not exist in the current tenant*");
    }

    [Fact]
    public async Task L_etat_rend_la_derniere_activite_reelle_et_non_updatedAt()
    {
        var run = RunLivre();
        var resultat = await Tools(run, JournalDu209()).GetRunStateAsync(run.Id.ToString());

        resultat.UpdatedAtUtc.Should().Be(Approbation);
        resultat.LastActionUtc.Should().Be(Approbation.AddSeconds(187));
        resultat.ActionCount.Should().Be(5);
    }

    [Fact]
    public async Task Un_run_qui_a_travaille_depuis_son_dernier_etat_le_dit()
    {
        var run = RunLivre();
        var resultat = await Tools(run, JournalDu209()).GetRunStateAsync(run.Id.ToString());

        resultat.Note.Should().NotBeNull();
        resultat.Note.Should().Contain("AwaitingG2 means G2 was granted");
        resultat.Note.Should().Contain("does NOT");
        resultat.Note.Should().Contain("get_run_journal");
    }

    [Fact]
    public async Task Un_run_dont_l_etat_est_a_jour_n_avertit_de_rien()
    {
        // Un avertissement permanent n'est plus lu (#118) : quand l'état suit l'activité, il n'y a
        // rien à signaler.
        var run = RunLivre();
        run.UpdatedAtUtc = Approbation.AddSeconds(200);

        var resultat = await Tools(run, JournalDu209()).GetRunStateAsync(run.Id.ToString());

        resultat.Note.Should().BeNull();
    }

    [Fact]
    public async Task Un_run_sans_aucune_action_n_avertit_de_rien()
    {
        var run = RunLivre();
        var resultat = await Tools(run, new Journal()).GetRunStateAsync(run.Id.ToString());

        resultat.LastActionUtc.Should().BeNull();
        resultat.ActionCount.Should().Be(0);
        resultat.Note.Should().BeNull();
    }

    [Fact]
    public void Le_journal_est_annonce_dans_le_catalogue()
    {
        // #103 — un tool livré mais absent du catalogue est invisible des sessions connectées.
        ToolSurface.AllNames.Should().Contain("get_run_journal");
    }
}
