using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-705 / ADR-014 : le scan des actions **critiques** (destructives) d'un besoin. Distinct du
/// screening I6 : une suppression peut être légitime, mais exige une validation humaine en chat.
/// </summary>
public class CriticalActionScanTests
{
    [Theory]
    [InlineData("Supprimer la table contoso_expense devenue obsolète")]
    [InlineData("Retirer la colonne montant du formulaire")]
    [InlineData("Delete the plugin step on Create")]
    [InlineData("Désactiver le plugin de recalcul")]
    public void A_destructive_request_requires_human_validation(string content)
    {
        var result = CriticalActionScan.Analyze(content);

        result.RequiresHumanValidation.Should().BeTrue();
        result.Actions.Should().NotBeEmpty();
        result.Actions[0].Excerpt.Should().NotBeEmpty("l'extrait aide l'humain à décider");
    }

    [Fact]
    public void Data_deletion_is_flagged_as_critical()
    {
        CriticalActionScan.Analyze("Purger les données de test du rapport de frais")
            .Actions.Should().Contain(a => a.Action == "data deletion");
    }

    [Theory]
    [InlineData("Ajouter une colonne Catégorie et une vue triée par montant")]
    [InlineData("Créer une table Fournisseur avec une relation vers les lignes")]
    [InlineData("")]
    public void A_non_destructive_request_needs_no_validation(string content)
    {
        CriticalActionScan.Analyze(content).RequiresHumanValidation.Should().BeFalse();
    }

    [Theory]
    [InlineData("delete the expense table")]
    [InlineData("purge the demo records")]
    [InlineData("deactivate the plugin step")]
    public void Le_libelle_d_une_action_critique_est_en_anglais(string texte)
    {
        // #173 — la surface d'un tool est en anglais sans exception. Ces libelles partaient en
        // francais au milieu d'un resultat anglais, sur un tenant dont le CLAUDE.md impose
        // l'anglais partout. Constate le 27/08/2026 sur le ticket sonde 212.
        var actions = CriticalActionScan.Analyze(texte).Actions;

        actions.Should().NotBeEmpty();
        actions.Should().OnlyContain(a => a.Action.All(c => c < 128),
            "un libelle accentue trahit une chaine restee en francais");
    }
}
