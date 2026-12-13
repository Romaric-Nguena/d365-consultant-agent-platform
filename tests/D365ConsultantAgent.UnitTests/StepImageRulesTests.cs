using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Les images d'étape, et les combinaisons qu'on refuse d'enregistrer.
///
/// <para><b>Pourquoi refuser plutôt que laisser faire.</b> Dataverse accepte certaines de ces
/// combinaisons et rend simplement une image <b>vide</b> à l'exécution. Le plugin part alors sur des
/// données absentes, sans la moindre erreur — un plugin qui « marche » et qui calcule faux. C'est la
/// même famille de faux verts que #64 à #68, et la seule parade est de refuser au moment où l'on
/// peut encore expliquer pourquoi.</para>
///
/// <para>Le cas qui a motivé tout ceci : sur un <c>Delete</c>, la ligne n'existe plus quand le
/// plugin s'exécute. Sans PreImage, il ne peut pas savoir à quel parent elle appartenait — le
/// scénario n'est pas dégradé, il est <b>impossible</b>.</para>
/// </summary>
public class StepImageRulesTests
{
    private sealed class FakeRuns(Run run) : IRunLifecycleService
    {
        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<Run?>(run);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public DataversePluginStepSpec? Spec { get; private set; }

        public override Task<DataverseTableInfo> GetTableInfoAsync(string logicalName, CancellationToken ct = default) =>
            Task.FromResult(new DataverseTableInfo(
                logicalName, 10001, $"{logicalName}id",
                ["contoso_expenseamount", "contoso_expensereport", "demo_vatratedec", "statecode"]));

        public override Task<Guid> RegisterPluginStepAsync(DataversePluginStepSpec spec, CancellationToken ct = default)
        {
            Spec = spec;
            return Task.FromResult(Guid.NewGuid());
        }

        public override Task AddSolutionComponentAsync(
            string solutionUniqueName, int componentType, Guid componentId,
            bool addRequiredComponents, bool doNotIncludeSubcomponents, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class NoopJournal : IActionLogStore
    {
        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default) => Task.FromResult(e);

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>([]);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class NoopUsage : IUsageRecorder
    {
        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private readonly Run _run = new() { WorkItemId = "177", FixSolutionUniqueName = "FIX_DEMO_177_delete" };
    private readonly FakeGateway _gateway = new();

    private PluginRegistrationService Service() =>
        new(new FakeRuns(_run), _gateway, new NoopJournal(), new NoopUsage());

    private Task<PluginStepResult> Enregistrer(
        string message, string stage, StepImageInput image, IReadOnlyList<string>? filtrage = null) =>
        Service().RegisterStepAsync(_run.Id, new RegisterStepInput(
            "Contoso.ExpensePlugins.ExpenseLineTotalPlugin", message, "contoso_expense", stage,
            FilteringAttributes: filtrage, Images: [image]));

    [Fact]
    public async Task A_pre_image_on_delete_is_registered_with_its_columns()
    {
        // Le cas qui rend le Delete faisable du tout.
        await Enregistrer("Delete", "PostOperation", new StepImageInput(
            "PreLigne", "PreImage", ["contoso_expensereport", "contoso_expenseamount"]));

        var image = _gateway.Spec!.Images.Should().ContainSingle().Subject;
        image.Alias.Should().Be("PreLigne");
        image.IsPreImage.Should().BeTrue();
        image.Attributes.Should().BeEquivalentTo(["contoso_expensereport", "contoso_expenseamount"]);
    }

    [Fact]
    public async Task A_post_image_on_delete_is_refused_with_the_reason()
    {
        // Enregistrable côté plateforme, et vide à l'exécution : exactement ce qu'on refuse.
        var act = () => Enregistrer("Delete", "PostOperation", new StepImageInput("Apres", "PostImage"));

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("no longer exists").And.Contain("PreImage");
        _gateway.Spec.Should().BeNull("un refus n'écrit rien");
    }

    [Fact]
    public async Task A_pre_image_on_create_is_refused()
    {
        var act = () => Enregistrer("Create", "PostOperation", new StepImageInput("Avant", "PreImage"));

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("does not exist yet");
    }

    [Fact]
    public async Task A_post_image_before_the_operation_is_refused()
    {
        // « Après » n'existe pas avant que l'opération ait eu lieu.
        var act = () => Enregistrer(
            "Update", "PreOperation", new StepImageInput("Apres", "PostImage"), ["contoso_expenseamount"]);

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("PostOperation");
    }

    [Fact]
    public async Task No_image_exists_in_pre_validation()
    {
        var act = () => Enregistrer(
            "Update", "PreValidation", new StepImageInput("Avant", "PreImage"), ["contoso_expenseamount"]);

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("PreValidation");
    }

    [Fact]
    public async Task An_image_column_that_does_not_exist_is_refused()
    {
        // Une image qui nomme une colonne absente revient vide, sans erreur — même piège, un cran
        // plus bas. On le ferme au même endroit et pour la même raison.
        var act = () => Enregistrer("Delete", "PostOperation", new StepImageInput(
            "PreLigne", "PreImage", ["contoso_expensereport", "demo_colonne_absente"]));

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("demo_colonne_absente").And.Contain("comes back empty");
    }

    [Fact]
    public async Task An_image_without_an_alias_is_refused()
    {
        // L'alias est le contrat entre l'enregistrement et le code : sans lui, le plugin ne peut
        // désigner l'image nulle part.
        var act = () => Enregistrer("Delete", "PostOperation", new StepImageInput("  ", "PreImage"));

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("alias");
    }

    [Fact]
    public async Task A_step_class_cannot_be_registered_on_another_message()
    {
        // Le nom de la classe EST l'enregistrement. Si les deux peuvent diverger, le benefice de
        // toute la structure disparait : on croirait lire l'enregistrement dans l'arbre du code
        // alors qu'il dirait autre chose.
        var act = () => Service().RegisterStepAsync(_run.Id, new RegisterStepInput(
            "Contoso.ExpensePlugins.contoso_expense.PostUpdate", "Create", "contoso_expense"));

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("PostUpdate").And.Contain("Update");
        _gateway.Spec.Should().BeNull("un refus n'ecrit rien");
    }

    [Fact]
    public async Task A_step_class_cannot_be_registered_on_another_stage()
    {
        var act = () => Service().RegisterStepAsync(_run.Id, new RegisterStepInput(
            "Contoso.ExpensePlugins.contoso_expense.PostDelete", "Delete", "contoso_expense",
            Stage: "PreOperation"));

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("PostOperation");
    }

    [Fact]
    public async Task A_conforming_registration_passes()
    {
        await Service().RegisterStepAsync(_run.Id, new RegisterStepInput(
            "Contoso.ExpensePlugins.contoso_expense.PostDelete", "Delete", "contoso_expense"));

        _gateway.Spec!.Message.Should().Be("Delete");
    }

    [Fact]
    public async Task A_legacy_class_name_is_left_alone()
    {
        // Patrimoine : une assembly existante aux noms libres doit rester enregistrable, sinon
        // D365ConsultantAgent ne sert a rien sur les projets qu'il est cense reprendre.
        await Service().RegisterStepAsync(_run.Id, new RegisterStepInput(
            "Contoso.ExpensePlugins.ExpenseLineTotalPlugin", "Create", "contoso_expense"));

        _gateway.Spec!.PluginTypeName.Should().EndWith("ExpenseLineTotalPlugin");
    }

    [Fact]
    public async Task A_step_without_images_stays_exactly_as_before()
    {
        await Service().RegisterStepAsync(_run.Id, new RegisterStepInput(
            "Contoso.ExpensePlugins.ExpenseLineTotalPlugin", "Create", "contoso_expense"));

        _gateway.Spec!.Images.Should().BeNull("ne rien demander ne doit rien changer au comportement existant");
    }
}
