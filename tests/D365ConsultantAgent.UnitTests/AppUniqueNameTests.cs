using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// L10a — le nom unique d'une application model-driven.
///
/// <para>Dataverse n'y accepte que des lettres et des chiffres ASCII. La règle est banale ; ce qui
/// ne l'est pas, c'est <b>quand</b> on la découvre : un refus de la plateforme survient à
/// l'écriture, donc <b>après</b> la gate G1 — et un plan approuvé qu'on ne peut pas exécuter doit
/// être refait approuver. On refuse donc en amont, avec une proposition.</para>
/// </summary>
public class AppUniqueNameTests
{
    [Theory]
    [InlineData("SuiviDossiers")]
    [InlineData("App2026")]
    [InlineData("Ab")]
    public void Un_nom_conforme_passe(string nom)
    {
        AppUniqueName.Refusal(nom).Should().BeNull();
    }

    [Theory]
    [InlineData("Suivi des dossiers", "espace")]
    [InlineData("SuiviDéjàLà", "accent")]
    [InlineData("suivi-dossiers", "tiret")]
    [InlineData("2026App", "commence par un chiffre")]
    [InlineData("", "vide")]
    [InlineData("   ", "blanc")]
    public void Un_nom_refuse_par_la_plateforme_est_refuse_ICI(string nom, string _)
    {
        AppUniqueName.Refusal(nom).Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Le_refus_dit_la_regle_ET_ce_qu_il_ne_faut_pas_ecrire()
    {
        var motif = AppUniqueName.Refusal("Suivi des dossiers")!;

        motif.Should().Contain("letters and digits");
        motif.Should().Contain("publisher prefix", "le prefixe de l'editeur est ajoute par la plateforme, pas par nous");
    }

    [Theory]
    [InlineData("Suivi des dossiers", "Suividesdossiers")]
    [InlineData("Gestion des Frais 2026", "GestiondesFrais2026")]
    [InlineData("Réclamations clients", "Reclamationsclients")]
    [InlineData("2026 — bilan", "App2026bilan")]
    public void La_proposition_derive_du_nom_d_affichage(string affichage, string attendu)
    {
        AppUniqueName.Suggest(affichage).Should().Be(attendu);
    }

    [Fact]
    public void Ce_qui_est_propose_est_toujours_acceptable()
    {
        // La garantie qui compte : proposer un nom lui-même refusé serait pire que ne rien proposer.
        foreach (var affichage in new[] { "Suivi des dossiers", "Réclamations", "2026 — bilan", "É l é p h a n t" })
        {
            var propose = AppUniqueName.Suggest(affichage);
            propose.Should().NotBeNull();
            AppUniqueName.Refusal(propose).Should().BeNull($"« {affichage} » → « {propose} »");
        }
    }

    [Fact]
    public void Un_nom_d_affichage_sans_lettre_ni_chiffre_ne_donne_aucune_proposition()
    {
        // Mieux vaut ne rien proposer qu'inventer : on ne renomme pas l'application d'un client en
        // silence.
        AppUniqueName.Suggest("— … —").Should().BeNull();
        AppUniqueName.Suggest("   ").Should().BeNull();
    }
}
