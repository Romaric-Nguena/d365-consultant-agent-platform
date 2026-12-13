using System.Text.Json;
using D365ConsultantAgent.Mcp.Tools;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Un argument imbriqué peut arriver comme tableau ou comme chaîne contenant un tableau.
///
/// <para>Constaté le 03/08/2026 en enregistrant le premier step à image : le serveur était à jour,
/// le client avait sa liste d'outils <b>en cache</b> — donc aucun schéma pour le nouveau paramètre —
/// et l'envoyait en chaîne. L'appel échouait sur « The JSON value could not be converted ».</para>
///
/// <para>Ces tests figent les <b>deux</b> formes : réparer la seconde en cassant la première serait
/// un progrès net de zéro.</para>
/// </summary>
public class JsonOrStringArrayConverterTests
{
    private static readonly JsonSerializerOptions Options = Creer();

    private static JsonSerializerOptions Creer()
    {
        var options = new JsonSerializerOptions(JsonSerializerOptions.Default) { PropertyNameCaseInsensitive = true };
        options.Converters.Add(new JsonOrStringArrayConverter<StepImageArg>());
        return options;
    }

    private static StepImageArg[]? Lire(string json) =>
        JsonSerializer.Deserialize<StepImageArg[]>(json, Options);

    [Fact]
    public void A_real_array_is_read_as_before()
    {
        var images = Lire("""[{"alias":"PreLigne","type":"PreImage","attributes":["contoso_expensereport"]}]""");

        var image = images.Should().ContainSingle().Subject;
        image.Alias.Should().Be("PreLigne");
        image.Type.Should().Be("PreImage");
        image.Attributes.Should().BeEquivalentTo(["contoso_expensereport"]);
    }

    [Fact]
    public void An_array_wrapped_in_a_string_is_read_too()
    {
        // La forme qu'envoie un client au schéma périmé.
        var images = Lire("""
            "[{\"alias\":\"PreLigne\",\"type\":\"PreImage\",\"attributes\":[\"contoso_expensereport\"]}]"
            """);

        images.Should().ContainSingle().Which.Alias.Should().Be("PreLigne");
    }

    [Fact]
    public void Null_and_empty_stay_null()
    {
        Lire("null").Should().BeNull();
        Lire("\"\"").Should().BeNull();
    }

    [Fact]
    public void A_string_that_is_not_an_array_still_fails()
    {
        // La tolérance porte sur l'EMBALLAGE, pas sur le contenu : une valeur qui n'a rien à voir
        // doit toujours être rejetée, sans quoi on aurait échangé une erreur franche contre un
        // silence.
        var act = () => Lire("\"pas du json\"");

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Case_does_not_matter_on_the_property_names()
    {
        // Les clients n'emploient pas tous la même casse ; le contrat porte sur les noms, pas dessus.
        Lire("""[{"Alias":"PreLigne","Type":"PreImage"}]""")
            .Should().ContainSingle().Which.Alias.Should().Be("PreLigne");
    }
}
