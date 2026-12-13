using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-708. Ces tests portent sur la seule règle qui compte dans ce tool : <b>une liste vide ne doit
/// jamais pouvoir se lire comme « le plugin n'a pas échoué »</b>. Le reste (interroger
/// <c>plugintracelog</c>) est de la plomberie ; ceci décide de ce qu'un agent conclura.
/// </summary>
public class PluginTraceDiagnosticsTests
{
    [Fact]
    public void Tracing_off_is_said_out_loud_even_though_there_is_nothing_to_report()
    {
        // Le cas par défaut de Dataverse, et le plus trompeur : aucune trace n'existe pour personne.
        var diagnostic = PluginTraceDiagnostics.Describe(
            PluginTraceSetting.Off, new PluginTraceQuery(), found: 0);

        diagnostic.Should().NotBeNull();
        diagnostic.Should().Contain("OFF");
        diagnostic.Should().Contain("not evidence that the plugin did not fail",
            "c'est la conclusion fausse que ce message existe pour empêcher");
        diagnostic.Should().Contain("Plug-in trace log", "un constat sans le geste se rediagnostique à chaque fois");
    }

    [Fact]
    public void An_unreadable_setting_is_not_reported_as_switched_off()
    {
        // Une identité applicative peut ne pas lire `organization`. Dire « la trace est éteinte »
        // sur une lecture ratée serait une affirmation inventée — précisément le défaut visé.
        var diagnostic = PluginTraceDiagnostics.Describe(
            PluginTraceSetting.Unknown, new PluginTraceQuery(), found: 0);

        diagnostic.Should().Contain("could not be read");
        diagnostic.Should().NotContain("OFF");
    }

    [Fact]
    public void Asking_for_everything_on_an_exceptions_only_environment_is_flagged()
    {
        var diagnostic = PluginTraceDiagnostics.Describe(
            PluginTraceSetting.ExceptionsOnly, new PluginTraceQuery(OnlyErrors: false), found: 0);

        diagnostic.Should().Contain("only logs EXCEPTIONS");
    }

    [Fact]
    public void An_empty_window_names_the_retention_rather_than_declaring_success()
    {
        var recent = PluginTraceDiagnostics.Describe(
            PluginTraceSetting.All, new PluginTraceQuery(SinceMinutes: 60), found: 0);
        recent.Should().Contain("60 minutes");
        recent.Should().Contain("widen sinceMinutes");

        var whole = PluginTraceDiagnostics.Describe(
            PluginTraceSetting.All, new PluginTraceQuery(SinceMinutes: PluginTraceDiagnostics.RetentionMinutes),
            found: 0);
        whole.Should().Contain("24 hours", "au-delà de la rétention, l'absence de trace ne prouve rien");
    }

    [Fact]
    public void A_result_that_speaks_for_itself_carries_no_diagnostic()
    {
        // Un commentaire sur chaque réponse deviendrait un bruit qu'on cesse de lire.
        PluginTraceDiagnostics.Describe(PluginTraceSetting.All, new PluginTraceQuery(), found: 3)
            .Should().BeNull();
    }

    [Fact]
    public void A_cut_payload_travels_with_its_flag()
    {
        var big = new string('x', PluginTraceDiagnostics.PayloadLimit + 1);

        var cut = PluginTraceDiagnostics.Truncate(big, out var truncated);

        truncated.Should().BeTrue();
        cut!.Length.Should().Be(PluginTraceDiagnostics.PayloadLimit);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Object reference not set to an instance of an object.")]
    public void What_fits_is_left_intact_and_unflagged(string? payload)
    {
        var kept = PluginTraceDiagnostics.Truncate(payload, out var truncated);

        truncated.Should().BeFalse();
        kept.Should().Be(payload);
    }
}
