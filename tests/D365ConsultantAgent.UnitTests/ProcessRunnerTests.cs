using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Un binaire externe absent (cas de l'instance hébergée : ni `pac` ni `git` dans le conteneur)
/// doit produire un refus **lisible et actionnable**, jamais une exception système brute jetée à
/// l'agent — constat du test réel sur Claude le 20/07/2026.
/// </summary>
public class ProcessRunnerTests
{
    [Fact]
    public async Task A_missing_binary_yields_an_actionable_refusal()
    {
        var act = () => ProcessRunner.RunAsync(
            "pac-does-not-exist-anywhere", ["--version"], null, TimeSpan.FromSeconds(5), default);

        var ex = (await act.Should().ThrowAsync<ToolUnavailableException>()).Which;
        ex.Executable.Should().Be("pac-does-not-exist-anywhere");
        ex.Message.Should().Contain("consultant workstation", "the message must tell the human where this runs");
        ex.Message.Should().NotContain("Win32", "no raw system error leaks to the agent");
    }
}
