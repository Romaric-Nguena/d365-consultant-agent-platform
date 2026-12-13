using D365ConsultantAgent.Mcp.Telemetry;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Proposition #60 — la cause réelle d'une panne doit atteindre le consultant.
///
/// <para>Constaté le 30/07/2026 en jouant le parcours d'installation du runner : une base de
/// contrôle injoignable, puis une table absente du schéma, remontaient au client MCP sous le
/// <b>même</b> libellé — « An error occurred invoking 'get_webresource'. » La cause restait dans la
/// sortie d'erreur du serveur, que le client n'affiche pas.</para>
/// </summary>
public class ToolFailureTests
{
    [Fact]
    public void The_innermost_cause_is_the_one_that_names_the_problem()
    {
        // La panne reelle du 30/07 : trois enveloppes, et seule la derniere dit quelque chose.
        var exception = new InvalidOperationException(
            "An exception has been raised that is likely due to a transient failure.",
            new Exception("Failed to connect to 51.11.246.48:5432",
                new TimeoutException("Timeout during connection attempt")));

        var message = ToolFailure.Describe(exception);

        message.Should().Contain("Timeout during connection attempt",
            "c'est la cause interne qui nomme le probleme, pas l'enveloppe");
        message.Should().Contain("Failed to connect to 51.11.246.48:5432",
            "l'adresse visee permet de savoir QUI est injoignable");
    }

    [Fact]
    public void A_repeated_message_is_not_said_twice()
    {
        // EF Core et Npgsql recopient souvent le message de l'exception qu'ils portent.
        var exception = new InvalidOperationException("42P01: relation \"ff_clientprofile\" does not exist",
            new Exception("42P01: relation \"ff_clientprofile\" does not exist"));

        var message = ToolFailure.Describe(exception);

        message.Split("ff_clientprofile").Length.Should().Be(2, "la meme cause ne s'ecrit qu'une fois");
    }

    [Theory]
    [InlineData("Login failed. Password=tr3sSecret; Host=db")]
    [InlineData("Auth error: client_secret=abc.def~ghi and more")]
    [InlineData("Blob denied — AccountKey=Zm9vYmFyYmF6")]
    public void A_secret_never_reaches_the_client(string leaky)
    {
        // Un message d'erreur ne devrait pas porter de secret, mais il traverse ici sans qu'on
        // sache d'ou il vient : le filet coute une expression reguliere.
        var message = ToolFailure.Describe(new Exception(leaky));

        message.Should().Contain("***");
        foreach (var interdit in new[] { "tr3sSecret", "abc.def~ghi", "Zm9vYmFyYmF6" })
        {
            message.Should().NotContain(interdit);
        }
    }

    [Fact]
    public void A_message_without_a_cause_still_names_the_failure_type()
    {
        // Une exception sans message ne doit pas produire « a echoue : » suivi de rien.
        ToolFailure.Describe(new TimeoutException(string.Empty))
            .Should().Contain("TimeoutException");
    }

    [Fact]
    public void A_very_long_chain_is_cut_rather_than_flooding_the_conversation()
    {
        var bavard = new Exception(new string('x', 2000));

        var message = ToolFailure.Describe(bavard);

        message.Length.Should().BeLessThanOrEqualTo(601);
        message.Should().EndWith("…");
    }
}
