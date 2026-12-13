using System.Text.Json;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Proposition #42 — les deux configurations MCP livrées aux consultants (VS Code et Visual
/// Studio) ne sont pas interchangeables, et la différence est <b>silencieuse</b> : Visual Studio
/// ne substitue pas les <c>${input:…}</c> de VS Code, il laisse le placeholder tel quel. Le
/// consultant obtient un serveur qui ne démarre pas, sans message qui l'explique.
///
/// <para>Ces tests empêchent la régression la plus probable : recopier le fichier VS Code pour
/// fabriquer celui de Visual Studio, et réintroduire ce qui ne s'y transpose pas.</para>
/// </summary>
public class ClientConfigurationTests
{
    /// <summary>
    /// Les tests s'exécutent depuis <c>bin/</c> : on remonte jusqu'au dossier qui porte la
    /// solution plutôt que de coder un nombre de « .. » qui casserait au premier déplacement.
    /// </summary>
    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "D365ConsultantAgent.sln")))
        {
            directory = directory.Parent;
        }

        directory.Should().NotBeNull("les tests doivent être exécutés depuis le dépôt");
        return directory!.FullName;
    }

    private static string VisualStudioConfig() => Path.Combine(RepoRoot(), "clients", "vs", ".mcp.json");

    [Fact]
    public void The_visual_studio_configuration_is_strict_json()
    {
        // Visual Studio applique un schéma JSON à ce fichier : un commentaire, une virgule finale,
        // et il refuse de charger les serveurs. Le fichier VS Code, lui, est du JSONC — c'est
        // précisément pourquoi il ne peut pas servir ici.
        var json = File.ReadAllText(VisualStudioConfig());

        var lire = () => JsonDocument.Parse(json);

        lire.Should().NotThrow("Visual Studio n'accepte pas le JSON avec commentaires");
    }

    [Fact]
    public void The_visual_studio_configuration_carries_no_vs_code_substitutions()
    {
        // `inputs` et `${input:…}` sont une fonction de VS Code, absente de la spécification MCP.
        // Recopiés ici, ils ne seraient pas remplacés : l'URL contiendrait littéralement
        // « ${input:dataverse-org} ».
        var json = File.ReadAllText(VisualStudioConfig());

        json.Should().NotContain("${input:", "Visual Studio ne substitue pas les entrées de VS Code");

        using var document = JsonDocument.Parse(json);
        document.RootElement.TryGetProperty("inputs", out _).Should().BeFalse(
            "le bloc `inputs` n'a de sens que dans VS Code");
    }

    [Fact]
    public void The_visual_studio_configuration_names_no_secret_and_no_tenant_header()
    {
        // Depuis ADR-015 l'environnement est désigné par le CHEMIN de l'URL de connecteur.
        // Un en-tête de tenant serait un reliquat — et surtout, aucune valeur secrète ne doit
        // jamais figurer dans un fichier destiné au dépôt d'un client (invariant I9).
        var json = File.ReadAllText(VisualStudioConfig());

        json.Should().NotContain("X-D365ConsultantAgent-Tenant", "la tenancy est dans le chemin, plus dans un en-tête");
        json.Should().NotContain("secret", "aucun secret ne figure dans une configuration livrée");
        json.Should().NotContain("password");
    }

    [Fact]
    public void Both_transports_the_consultant_needs_are_declared()
    {
        // Le scénario plugin exige les DEUX : le runner local compile, le serveur hébergé déploie
        // avec le secret du coffre. Livrer l'un sans l'autre casserait ce découpage.
        using var document = JsonDocument.Parse(File.ReadAllText(VisualStudioConfig()));
        var servers = document.RootElement.GetProperty("servers");

        servers.GetProperty("d365agent").TryGetProperty("url", out _).Should().BeTrue(
            "le serveur hébergé se joint par URL (HTTP)");
        servers.GetProperty("d365agent-runner").TryGetProperty("command", out _).Should().BeTrue(
            "le runner local se lance en stdio, par une commande");
    }

    [Fact]
    public void Every_role_shipped_for_vs_code_exists_for_visual_studio_too()
    {
        // Visual Studio ne connaît pas les `.agent.md` : chaque rôle doit avoir son `.prompt.md`,
        // sinon un consultant sous VS travaille sans le rôle correspondant.
        var root = RepoRoot();
        var roles = Directory.GetFiles(Path.Combine(root, ".github", "agents"), "*.agent.md")
            .Select(f => Path.GetFileName(f).Replace(".agent.md", string.Empty))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        roles.Should().NotBeEmpty();

        var prompts = Directory.GetFiles(Path.Combine(root, ".github", "prompts"), "*.prompt.md")
            .Select(f => Path.GetFileName(f).Replace(".prompt.md", string.Empty))
            .ToList();

        roles.Should().OnlyContain(role => prompts.Contains(role));
    }
}
