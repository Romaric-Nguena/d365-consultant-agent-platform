using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #90 — la copie de travail du pipeline est celle que le <b>consultant</b> a ouverte.
///
/// <para><b>Le défaut, mesuré le 12/08/2026.</b> Le runner clonait le dépôt du client dans
/// <c>%TEMP%</c>, dossier dérivé de l'URL. Il existait donc <b>deux copies</b> du même dépôt sur le
/// poste, et l'agent écrivait dans celle que l'humain ne voit pas : après un ticket complet, le
/// clone ouvert dans Visual Studio était toujours au commit de la veille, sans une ligne du code
/// livré. Le consultant ne pouvait ni relire, ni retoucher, ni déboguer ce qui venait d'être écrit
/// en son nom.</para>
///
/// <para>La dérivation par URL avait sa raison (F-707) : isoler les clients sur un serveur
/// <b>partagé</b>. Sur un poste, il n'y a qu'un dépôt ouvert — elle n'isolait rien et dédoublait.</para>
/// </summary>
public class ConsultantWorkspaceTests : IDisposable
{
    private readonly string _racine = Path.Combine(Path.GetTempPath(), "d365agent-ws", Guid.NewGuid().ToString("N"));

    private sealed class Sources(params SourceRepo[] repos) : ISourceRepoProvider
    {
        public IReadOnlyList<SourceRepo> GetSourceRepos() => repos;
    }

    /// <summary>Il n'a qu'un rôle ici : dire s'il a été appelé. Un clone est le défaut à prouver absent.</summary>
    private sealed class TrackerQuiCloneJamais : IWorkTracker
    {
        public bool Clone { get; private set; }

        /// <summary>#93 : ce que le tracker repond quand on lui demande si le depot existe.</summary>
        public bool? DepotExiste { get; set; } = true;

        public Task<bool?> RepositoryExistsAsync(string repo, CancellationToken ct = default) =>
            Task.FromResult(DepotExiste);

        public Task<string> CloneOrUpdateRepoAsync(string u, string? b = null, bool d = true, CancellationToken ct = default)
        {
            Clone = true;
            return Task.FromResult("/copie/temporaire");
        }

        public Task<IReadOnlyList<RepositoryFile>> ReadRepositoryFilesAsync(
            string r, string b, IReadOnlyCollection<string> e, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<WorkTrackerPullRequest> CreatePullRequestAsync(WorkTrackerPullRequestSpec s, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<WorkTrackerWorkItemUpdate> UpdateWorkItemAsync(WorkTrackerWorkItemSpec s, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<WorkTrackerWorkItem?> GetWorkItemAsync(string w, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Un dépôt local, avec un <c>origin</c> **local lui aussi** (un dépôt nu à côté).
    ///
    /// <para>Une URL fictive ferait partir le <c>fetch</c> du pipeline sur le réseau : lent, et
    /// dépendant d'un DNS qu'un test n'a pas à consulter. Le nom du dépôt — seul élément que la
    /// vérification compare — est identique dans les deux formes.</para>
    /// </summary>
    private string DepotGit(string nomDepot, string? nomOrigin = null)
    {
        var chemin = Path.Combine(_racine, nomDepot);
        Directory.CreateDirectory(chemin);
        Git(chemin, "init", "--initial-branch=main");

        if (nomOrigin is not null)
        {
            var nu = Path.Combine(_racine, "remotes", $"{nomOrigin}.git");
            Directory.CreateDirectory(nu);
            Git(nu, "init", "--bare");
            Git(chemin, "remote", "add", "origin", nu);
        }

        return chemin;
    }

    private static void Git(string cwd, params string[] args)
    {
        var info = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        using var p = System.Diagnostics.Process.Start(info)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
    }

    private static TenantPluginWorkspace Workspace(ISourceRepoProvider sources, IWorkTracker tracker, string? workspacePath) =>
        new(sources, tracker,
            new AdoOptions { OrgUrl = "https://dev.azure.com/contoso", Project = "TMA", Pat = "p" },
            new PluginPipelineOptions { WorkspacePath = workspacePath });

    [Fact]
    public async Task La_copie_du_consultant_est_utilisee_telle_quelle_sans_second_clone()
    {
        var clone = DepotGit("D365ConsultantAgentTest2", "D365ConsultantAgentTest2");
        var tracker = new TrackerQuiCloneJamais();

        var copie = await Workspace(new Sources(new SourceRepo("D365ConsultantAgentTest2", "main")), tracker, clone)
            .GetWorkingCopyAsync();

        copie.Should().Be(clone, "l'agent doit écrire là où le consultant regarde");
        tracker.Clone.Should().BeFalse("un second exemplaire du dépôt est précisément le défaut corrigé");
    }

    [Fact]
    public async Task Une_copie_qui_pointe_sur_un_AUTRE_depot_est_refusee_en_nommant_les_deux()
    {
        // La vérification remplace l'isolation par dérivation : au lieu de fabriquer un dossier par
        // client, on constate que celui-ci est le bon. Une erreur devient un refus, pas un travail
        // silencieux au mauvais endroit.
        var clone = DepotGit("AutreClient", "AutreClient");

        var acte = () => Workspace(new Sources(new SourceRepo("D365ConsultantAgentTest2", "main")),
            new TrackerQuiCloneJamais(), clone).GetWorkingCopyAsync();

        var erreur = await acte.Should().ThrowAsync<PluginPipelineException>();
        erreur.Which.Message.Should().Contain("AutreClient").And.Contain("D365ConsultantAgentTest2");
    }

    [Fact]
    public async Task Un_chemin_qui_n_est_pas_un_depot_git_est_refuse_avec_le_geste()
    {
        var dossier = Path.Combine(_racine, "pas-un-depot");
        Directory.CreateDirectory(dossier);

        var acte = () => Workspace(new Sources(new SourceRepo("D365ConsultantAgentTest2", "main")),
            new TrackerQuiCloneJamais(), dossier).GetWorkingCopyAsync();

        (await acte.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("WorkspacePath").And.Contain(".git");
    }

    [Fact]
    public async Task Sans_chemin_configure_le_comportement_d_avant_est_conserve()
    {
        // Zéro régression : une CI, ou un poste sans clone, doit continuer de fonctionner.
        var tracker = new TrackerQuiCloneJamais();

        await Workspace(new Sources(new SourceRepo("D365ConsultantAgentTest2", "main")), tracker, workspacePath: null)
            .GetWorkingCopyAsync();

        tracker.Clone.Should().BeTrue();
    }

    [Fact]
    public async Task Un_depot_DECLARE_mais_INEXISTANT_est_refuse_en_disant_qui_doit_le_creer()
    {
        // #93. Un client onboarde sans code source echouait ici sur « repository not found » de
        // git, au milieu d'un ticket — un message qui parle de git, alors que la cause est en amont
        // et que la reponse n'est pas technique.
        var tracker = new TrackerQuiCloneJamais { DepotExiste = false };

        var act = () => Workspace(new Sources(new SourceRepo("DepotAbsent", "main")), tracker, workspacePath: null)
            .GetWorkingCopyAsync();

        var refus = (await act.Should().ThrowAsync<PluginPipelineException>()).Which.Message;
        refus.Should().Contain("DepotAbsent", "le refus nomme le depot declare");
        refus.Should().Contain("never creates one", "et dit pourquoi D365ConsultantAgent ne le fait pas a votre place");
        refus.Should().Contain("console", "et ou corriger si c'est une faute de frappe");
        tracker.Clone.Should().BeFalse("on ne tente meme pas le clone");
    }

    [Fact]
    public async Task Un_depot_dont_l_existence_est_INDETERMINABLE_ne_bloque_rien()
    {
        // « Je ne sais pas » n'est pas « il n'existe pas ». Sans jeton Azure DevOps, ou hors ligne,
        // conclure a l'absence bloquerait un consultant dont le depot est parfaitement reel.
        var tracker = new TrackerQuiCloneJamais { DepotExiste = null };

        await Workspace(new Sources(new SourceRepo("D365ConsultantAgentTest2", "main")), tracker, workspacePath: null)
            .GetWorkingCopyAsync();

        tracker.Clone.Should().BeTrue();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_racine))
            {
                foreach (var f in Directory.EnumerateFiles(_racine, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                }

                Directory.Delete(_racine, recursive: true);
            }
        }
        catch (IOException)
        {
            // Un dossier temporaire laissé derrière ne justifie pas de faire échouer une suite verte.
        }
    }
}
