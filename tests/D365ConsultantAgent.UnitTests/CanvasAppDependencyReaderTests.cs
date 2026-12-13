using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// L10b — lecture des dependances d'une app canvas. Microsoft ne documente pas la forme de ces deux
/// colonnes JSON : la lecture est donc volontairement tolerante, et ce qu'elle ne reconnait pas est
/// DIT plutot que rendu comme une absence de dependances.
/// </summary>
public class CanvasAppDependencyReaderTests
{
    [Fact]
    public void Les_connecteurs_sont_lus_par_leur_nom_d_affichage()
    {
        const string json = """
        {
          "e1": { "displayName": "Office 365 Outlook", "id": "/providers/Microsoft.PowerApps/apis/shared_office365" },
          "e2": { "displayName": "SharePoint" }
        }
        """;

        var lu = CanvasAppDependencyReader.Read(json, null);

        lu.Connectors.Should().Contain(["Office 365 Outlook", "SharePoint"]);
        lu.Unrecognised.Should().BeNull();
    }

    [Fact]
    public void Un_connecteur_sans_nom_lisible_est_tire_de_son_chemin_d_api()
    {
        // « /providers/Microsoft.PowerApps/apis/shared_sql » : le dernier segment est souvent la
        // seule trace lisible, et rendre une liste vide serait pire que rendre « shared_sql ».
        var lu = CanvasAppDependencyReader.Read(
            """{ "e1": { "id": "/providers/Microsoft.PowerApps/apis/shared_sql" } }""", null);

        lu.Connectors.Should().ContainSingle().Which.Should().Be("shared_sql");
    }

    [Fact]
    public void Les_tables_sont_lues_QUEL_QUE_SOIT_leur_niveau_d_imbrication()
    {
        // La forme reelle imbrique les sources de donnees sous une cle de connexion. Un modele type
        // deduit d'un echantillon casserait a la premiere variante — et il casserait en silence.
        const string json = """
        {
          "default.cds": {
            "dataSources": {
              "Comptes":  { "entitySetName": "accounts",  "logicalName": "account" },
              "Depenses": { "logicalName": "contoso_expense" }
            }
          }
        }
        """;

        var lu = CanvasAppDependencyReader.Read(null, json);

        lu.Tables.Should().Contain(["account", "accounts", "contoso_expense"]);
        lu.Unrecognised.Should().BeNull();
    }

    [Fact]
    public void Une_forme_NON_RECONNUE_est_dite_et_non_rendue_comme_une_absence_de_dependances()
    {
        // Le defaut qu'on refuse : deux listes vides laissent conclure « cette app ne depend de
        // rien », ce qui est une conclusion et non une lecture.
        var lu = CanvasAppDependencyReader.Read("""{ "quelqueChose": { "inconnu": 42 } }""", null);

        lu.Connectors.Should().BeEmpty();
        lu.Tables.Should().BeEmpty();
        lu.Unrecognised.Should().Contain("was not recognised").And.Contain("Do not conclude");
    }

    [Fact]
    public void Un_JSON_INVALIDE_est_signale_nommement()
    {
        var lu = CanvasAppDependencyReader.Read("ceci n'est pas du json", null);

        lu.Unrecognised.Should().Contain("connectionreferences").And.Contain("not readable JSON");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    public void Une_app_SANS_dependance_ne_declenche_aucune_alerte(string? json)
    {
        // Le miroir du test precedent : absence reelle != forme incomprise. Alerter ici apprendrait
        // a ignorer l'alerte.
        var lu = CanvasAppDependencyReader.Read(json, json);

        lu.Connectors.Should().BeEmpty();
        lu.Tables.Should().BeEmpty();
        lu.Unrecognised.Should().BeNull();
    }
}
