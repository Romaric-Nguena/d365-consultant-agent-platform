using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Proposition #38 : l'absence d'un outil ne se découvrait qu'**au moment de l'appeler**. Pour un
/// runner distribué à un consultant d'ESN tierce, c'est trop tard — et pour un agent, cela signifie
/// tenter un build voué à l'échec (alerte #8).
/// </summary>
public class RunnerCapabilitiesTests
{
    private static IReadOnlyList<RunnerCapability> Probe(params string[] present) =>
        RunnerCapabilities.Probe(
            isOnPath: name => present.Contains(name),
            directoryExists: _ => present.Contains("net462"));

    [Fact]
    public void A_missing_tool_says_what_it_blocks_and_how_to_install_it()
    {
        // Un diagnostic qui dit seulement « absent » laisse le consultant sans issue.
        var git = Probe("dotnet").Single(c => c.Name == "git");

        git.Available.Should().BeFalse();
        git.Unlocks.Should().NotBeNullOrWhiteSpace();
        git.HowToInstall.Should().Contain("git-scm.com");
    }

    [Fact]
    public void An_available_tool_carries_no_installation_instruction()
    {
        var dotnet = Probe("dotnet").Single(c => c.Name == "dotnet");

        dotnet.Available.Should().BeTrue();
        dotnet.HowToInstall.Should().BeNull("on n'explique pas comment installer ce qui est là");
    }

    [Fact]
    public void Building_plugins_needs_both_the_sdk_and_the_net462_assemblies()
    {
        // C'est le résumé qui décide de la marche à suivre : compiler ici, ou passer par un poste
        // consultant. Les deux conditions sont nécessaires — le SDK seul ne suffit pas.
        static bool CanBuild(IReadOnlyList<RunnerCapability> probed) => probed
            .Where(c => c.Name is "dotnet" or "net462-reference-assemblies")
            .All(c => c.Available);

        CanBuild(Probe("dotnet", "net462")).Should().BeTrue();
        CanBuild(Probe("dotnet")).Should().BeFalse("sans les assemblies de référence, un plugin net462 ne compile pas");
        CanBuild(Probe("net462")).Should().BeFalse("sans SDK, rien ne compile");
        CanBuild(Probe()).Should().BeFalse();
    }

    [Fact]
    public void Pac_is_announced_as_optional()
    {
        // La livraison passe par la pull request : présenter `pac` comme obligatoire enverrait le
        // consultant installer un outil dont il n'a pas besoin.
        Probe().Single(c => c.Name == "pac").Unlocks.Should().Contain("optional");
    }

    [Fact]
    public void The_real_probe_runs_without_touching_the_machine()
    {
        // La sonde parcourt le PATH, elle ne lance aucun programme : elle ne doit avoir aucun effet
        // de bord sur le poste du consultant, et jamais échouer.
        var act = () => RunnerCapabilities.Probe();

        act.Should().NotThrow();
        RunnerCapabilities.Probe().Should().HaveCount(4);
    }
}
