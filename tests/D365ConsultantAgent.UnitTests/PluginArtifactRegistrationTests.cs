using System.Text;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Proposition #36 : séparer *qui construit* de *qui enregistre*. <c>deploy_plugin</c> fusionne
/// compilation et enregistrement, il exige donc un SDK .NET et une copie de travail — ce qui le
/// réserve au poste consultant. L'enregistrement seul n'a besoin que des octets et d'une connexion
/// Dataverse, que le serveur hébergé possède déjà.
/// </summary>
public class PluginArtifactRegistrationTests
{
    private sealed class FakeRuns(Run? run) : IRunLifecycleService
    {
        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) => Task.FromResult(run);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeArtifacts : IArtifactStore
    {
        public Dictionary<string, byte[]> Content { get; } = [];

        public Task<string> SaveAsync(ArtifactLocation location, Stream content, string contentType = "application/octet-stream", CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Stream> OpenReadAsync(string reference, CancellationToken ct = default) =>
            Content.TryGetValue(reference, out var bytes)
                ? Task.FromResult<Stream>(new MemoryStream(bytes))
                : throw new FileNotFoundException(reference);

        public Task<bool> ExistsAsync(string reference, CancellationToken ct = default) =>
            Task.FromResult(Content.ContainsKey(reference));
    }

    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public DataversePluginPackageSpec? Package { get; private set; }

        public DataversePluginAssemblySpec? Assembly { get; private set; }

        /// <summary>Ce que la FIX emporte réellement — le cœur du défaut #66.</summary>
        public List<(string Fix, int Type, Guid Id)> Ajouts { get; } = [];

        public override Task AddSolutionComponentAsync(
            string solutionUniqueName, int componentType, Guid componentId,
            bool addRequiredComponents, bool doNotIncludeSubcomponents, CancellationToken ct = default)
        {
            Ajouts.Add((solutionUniqueName, componentType, componentId));
            return Task.CompletedTask;
        }

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string s, CancellationToken ct = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "sample-publisher", "DEMO", "demo", false));

        public override Task<DataversePluginPackageResult> RegisterPluginPackageAsync(DataversePluginPackageSpec spec, CancellationToken ct = default)
        {
            Package = spec;
            return Task.FromResult(new DataversePluginPackageResult(
                Guid.NewGuid(), Guid.NewGuid(),
                spec.PluginTypeNames.ToDictionary(t => t, _ => Guid.NewGuid(), StringComparer.Ordinal)));
        }

        /// <summary>L'identifiant rendu à l'enregistrement : c'est lui qui doit rejoindre la FIX.</summary>
        public Guid AssemblyId { get; private set; }

        public override Task<DataversePluginAssemblyResult> RegisterPluginAssemblyAsync(DataversePluginAssemblySpec spec, CancellationToken ct = default)
        {
            Assembly = spec;
            AssemblyId = Guid.NewGuid();
            return Task.FromResult(new DataversePluginAssemblyResult(
                AssemblyId,
                spec.PluginTypeNames.ToDictionary(t => t, _ => Guid.NewGuid(), StringComparer.Ordinal)));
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
        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private readonly Run _run = new() { WorkItemId = "WI-36", FixSolutionUniqueName = "FIX_DEMO_36_probe" };
    private readonly FakeGateway _gateway = new();
    private readonly FakeArtifacts _artifacts = new();
    private readonly FakeJournal _journal = new();

    private PluginDeployer Deployer() =>
        new(new FakeRuns(_run), _gateway, _journal, new FakeUsage(), new PluginPipelineOptions(), null, _artifacts);

    /// <summary>« PK » : signature d'une archive zip, donc d'un plugin package.</summary>
    private static byte[] Package() => [(byte)'P', (byte)'K', 3, 4, .. Encoding.UTF8.GetBytes("zip")];

    /// <summary>« MZ » : signature d'un exécutable Windows, donc d'un assembly seul.</summary>
    private static byte[] Assembly() => [(byte)'M', (byte)'Z', 0x90, 0, .. Encoding.UTF8.GetBytes("dll")];

    [Fact]
    public async Task A_package_artifact_receives_the_publisher_prefix()
    {
        // Dataverse exige ce préfixe sur le nom unique d'un plugin package (constaté sur env-test2).
        // Il vient de l'éditeur de la FIX, jamais de l'appelant — sinon la liste blanche d'éditeurs
        // serait contournable en nommant l'artefact.
        _artifacts.Content["client/plugins/Contoso.Plugins.nupkg"] = Package();

        await Deployer().RegisterFromArtifactAsync(_run.Id, "client/plugins/Contoso.Plugins.nupkg", ["Contoso.EchoPlugin"]);

        _gateway.Package!.UniqueName.Should().Be("demo_Contoso.Plugins");
        _gateway.Assembly.Should().BeNull("un paquet ne passe pas par l'enregistrement d'assembly");
    }

    [Fact]
    public async Task An_already_prefixed_package_is_not_prefixed_twice()
    {
        _artifacts.Content["a/demo_Contoso.Plugins.nupkg"] = Package();

        await Deployer().RegisterFromArtifactAsync(_run.Id, "a/demo_Contoso.Plugins.nupkg", ["Contoso.EchoPlugin"]);

        _gateway.Package!.UniqueName.Should().Be("demo_Contoso.Plugins");
    }

    [Fact]
    public async Task A_bare_assembly_artifact_takes_the_assembly_path()
    {
        _artifacts.Content["a/Contoso.Plugins.dll"] = Assembly();

        await Deployer().RegisterFromArtifactAsync(_run.Id, "a/Contoso.Plugins.dll", ["Contoso.EchoPlugin"]);

        _gateway.Assembly!.Name.Should().Be("Contoso.Plugins");
        _gateway.Package.Should().BeNull();
    }

    [Fact]
    public async Task The_format_is_read_from_the_content_not_the_extension()
    {
        // Un artefact renommé ne doit pas changer la façon dont on le pose.
        _artifacts.Content["a/Contoso.Plugins.dll"] = Package();

        await Deployer().RegisterFromArtifactAsync(_run.Id, "a/Contoso.Plugins.dll", ["Contoso.EchoPlugin"]);

        _gateway.Package.Should().NotBeNull("le contenu est une archive, donc un paquet");
    }

    [Fact]
    public async Task A_missing_artifact_is_refused_and_journaled()
    {
        var act = () => Deployer().RegisterFromArtifactAsync(_run.Id, "a/absent.nupkg", ["Contoso.EchoPlugin"]);

        (await act.Should().ThrowAsync<PluginPipelineException>()).Which.Message.Should().Contain("was not found");
        _journal.Entries.Should().ContainSingle().Which.Outcome.Should().Be(ActionOutcome.Refused);
    }

    [Fact]
    public async Task No_plugin_type_is_refused_before_reading_anything()
    {
        var act = () => Deployer().RegisterFromArtifactAsync(_run.Id, "a/Contoso.Plugins.nupkg", []);

        await act.Should().ThrowAsync<PluginPipelineException>();
        _gateway.Package.Should().BeNull();
        _gateway.Assembly.Should().BeNull();
    }

    [Fact]
    public async Task The_registered_assembly_and_its_types_travel_with_the_FIX()
    {
        // #66, trouvé le 03/08/2026 en jouant T5 jusqu'à la livraison : seul le *step* rejoignait
        // la FIX. La solution partait donc avec des steps désignant un type de plugin absent, et
        // l'import chez le client aurait échoué — « A solution will fail to import in a target
        // environment when missing dependencies on unmanaged components are present », disait le
        // Solution Checker, en Medium non bloquant.
        //
        // Et `check_missing_dependencies` répondait « prêt » : il ne bloque que sur ce que le run a
        // touché, ce qui se lit dans le journal — où l'identifiant du type ne figurait nulle part,
        // le résultat ne portant que les NOMS. Un composant créé par le ticket passait donc pour
        // préexistant. Vrai dans l'environnement de dev où on venait de le poser ; faux ailleurs.
        _artifacts.Content["a/Contoso.Plugins.dll"] = Assembly();

        await Deployer().RegisterFromArtifactAsync(_run.Id, "a/Contoso.Plugins.dll", ["Contoso.EchoPlugin"]);

        // L'assembly seule : ses types voyagent avec elle, et les ajouter separement est refuse
        // par la plateforme. Verifie sur env-test2 le 03/08 — apres ce seul ajout, les deux lignes
        // de dependance sur le type ont disparu du rapport.
        _gateway.Ajouts.Should().ContainSingle().Which
            .Should().Be(("FIX_DEMO_36_probe", 91, _gateway.AssemblyId));
    }

    [Fact]
    public async Task What_the_FIX_received_is_journaled_with_its_identifiers()
    {
        // La trace est due deux fois : c'est une écriture (I5), et c'est elle que
        // `check_missing_dependencies` relit pour savoir ce que le run a touché. Sans les
        // identifiants dans la charge utile, le contrôle redevient aveugle exactement comme avant.
        _artifacts.Content["a/Contoso.Plugins.dll"] = Assembly();

        await Deployer().RegisterFromArtifactAsync(_run.Id, "a/Contoso.Plugins.dll", ["Contoso.EchoPlugin"]);

        var trace = _journal.Entries.Should().ContainSingle(e => e.ToolName == "add_plugin_to_fix").Subject;
        foreach (var id in _gateway.Ajouts.Select(a => a.Id))
        {
            trace.PayloadJson.Should().Contain(id.ToString(), "un identifiant absent du journal redevient « préexistant »");
        }
    }
}
