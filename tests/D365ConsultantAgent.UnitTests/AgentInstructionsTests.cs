using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Les instructions d'agent arrivent dans la copie du consultant, et <b>pas</b> dans le dépôt du
/// client. C'est ce qui permet à Copilot de savoir quoi faire sans livrer notre méthode de travail
/// au client, ni créer autant de copies divergentes que de TMA.
/// </summary>
public class AgentInstructionsTests : IDisposable
{
    private readonly string _racine = Path.Combine(Path.GetTempPath(), "d365agent-agent", Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _source;

    public AgentInstructionsTests()
    {
        _repo = Path.Combine(_racine, "repo");
        _source = Path.Combine(_racine, "livre");
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        Directory.CreateDirectory(Path.Combine(_source, "prompts"));
        File.WriteAllText(Path.Combine(_source, "copilot-instructions.md"), "# Regles D365ConsultantAgent");
        File.WriteAllText(Path.Combine(_source, "prompts", "d365agent-developpeur.prompt.md"), "# Role");
    }

    private string Exclude() => File.ReadAllText(Path.Combine(_repo, ".git", "info", "exclude"));

    [Fact]
    public async Task Les_instructions_sont_deposees_la_ou_Copilot_les_lit()
    {
        var deposes = await AgentInstructions.DeployAsync(_repo, _source);

        deposes.Should().Contain(".github/copilot-instructions.md")
            .And.Contain(".github/prompts/d365agent-developpeur.prompt.md");
        File.ReadAllText(Path.Combine(_repo, ".github", "copilot-instructions.md"))
            .Should().Contain("Regles D365ConsultantAgent");
    }

    [Fact]
    public async Task Elles_sont_exclues_du_suivi_git_SANS_toucher_au_gitignore_du_client()
    {
        File.WriteAllText(Path.Combine(_repo, ".gitignore"), "bin/\nobj/\n");

        await AgentInstructions.DeployAsync(_repo, _source);

        Exclude().Should().Contain("/.github/copilot-instructions.md");
        File.ReadAllText(Path.Combine(_repo, ".gitignore"))
            .Should().Be("bin/\nobj/\n", "le .gitignore est versionne : le modifier, c'est deja ecrire chez le client");
    }

    [Fact]
    public async Task Le_fichier_du_CLIENT_n_est_jamais_ecrase()
    {
        // Un dépôt peut déjà porter ses propres instructions Copilot. Les remplacer par les nôtres
        // serait une perte de travail déguisée en mise à jour.
        var cible = Path.Combine(_repo, ".github");
        Directory.CreateDirectory(cible);
        File.WriteAllText(Path.Combine(cible, "copilot-instructions.md"), "# Regles maison du client");

        var deposes = await AgentInstructions.DeployAsync(_repo, _source);

        File.ReadAllText(Path.Combine(cible, "copilot-instructions.md")).Should().Be("# Regles maison du client");
        deposes.Should().NotContain(".github/copilot-instructions.md");
        deposes.Should().Contain(".github/prompts/d365agent-developpeur.prompt.md", "le reste passe quand meme");
    }

    [Fact]
    public async Task Le_notre_est_RAFRAICHI_a_chaque_passage()
    {
        // C'est tout l'interet de ne pas le versionner : une regle qui evolue chez nous arrive chez
        // le consultant au ticket suivant, sans qu'il ait rien a faire.
        await AgentInstructions.DeployAsync(_repo, _source);
        File.WriteAllText(Path.Combine(_source, "copilot-instructions.md"), "# Regles D365ConsultantAgent v2");

        await AgentInstructions.DeployAsync(_repo, _source);

        File.ReadAllText(Path.Combine(_repo, ".github", "copilot-instructions.md")).Should().Contain("v2");
    }

    [Fact]
    public async Task Rejouer_n_empile_pas_les_exclusions()
    {
        await AgentInstructions.DeployAsync(_repo, _source);
        await AgentInstructions.DeployAsync(_repo, _source);

        Exclude().Split("/.github/copilot-instructions.md").Should().HaveCount(2, "une seule fois");
    }

    [Fact]
    public async Task Hors_d_une_copie_de_travail_git_on_ne_depose_rien()
    {
        var sansGit = Path.Combine(_racine, "pas-un-depot");
        Directory.CreateDirectory(sansGit);

        (await AgentInstructions.DeployAsync(sansGit, _source)).Should().BeEmpty();
        Directory.Exists(Path.Combine(sansGit, ".github")).Should().BeFalse();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            Directory.Delete(_racine, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
