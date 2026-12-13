using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #56 — une réponse de l'index doit dire son âge.
///
/// <para><b>Le défaut.</b> Le 30/07/2026, en jouant le ticket d'analyse T6,
/// <c>search_metadata_index</c> a rendu une liste vide pour une table créée et livrée deux jours
/// plus tôt. L'index datait d'avant cette livraison et <b>rien ne le signalait</b>. J'ai écrit une
/// cartographie fausse, et seul un recoupement avec un tool de lecture directe l'a corrigée.</para>
///
/// <para>La propriété qui compte n'est donc pas « une date est disponible » — elle l'était déjà,
/// par <c>GetLatestSnapshotAsync</c> — mais qu'un index périmé <b>avertisse en clair</b>. Ces tests
/// figent le contenu de l'avertissement, pas seulement sa présence.</para>
/// </summary>
public class KnowledgeFreshnessTests
{
    private static readonly DateTime Maintenant = new(2026, 7, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_recent_snapshot_carries_its_age_and_warns_about_nothing()
    {
        var etat = KnowledgeFreshness.Describe(
            new KnowledgeSnapshotInfo(Guid.NewGuid(), Maintenant.AddHours(-2), 6202), Maintenant);

        etat.Status.Should().Be(KnowledgeFreshness.Fresh);
        etat.AgeHours.Should().Be(2);
        etat.ComponentCount.Should().Be(6202);
        etat.Warning.Should().BeNull("un index a jour n'a rien a signaler");
    }

    [Fact]
    public void A_stale_snapshot_says_that_an_empty_answer_proves_nothing()
    {
        // Le cas reel du 30/07 : l'index datait d'avant la livraison de T2.
        var etat = KnowledgeFreshness.Describe(
            new KnowledgeSnapshotInfo(Guid.NewGuid(), Maintenant.AddHours(-50), 6100), Maintenant);

        etat.Status.Should().Be(KnowledgeFreshness.Stale);
        etat.AgeHours.Should().Be(50);
        etat.Warning.Should().NotBeNull();
        etat.Warning.Should().Contain("does NOT prove its absence",
            "c'est l'erreur exacte a empecher : lire une liste vide comme une absence");
        etat.Warning.Should().Contain("run_metadata_snapshot", "un avertissement doit dire quoi faire");
    }

    [Fact]
    public void An_empty_knowledge_base_is_distinguished_from_a_stale_one()
    {
        // « Jamais alimentee » et « perimee » appellent le meme geste mais ne se diagnostiquent
        // pas pareil : confondre les deux envoie chercher une regression inexistante.
        var etat = KnowledgeFreshness.Describe(null, Maintenant);

        etat.Status.Should().Be(KnowledgeFreshness.Never);
        etat.TakenAtUtc.Should().BeNull();
        etat.AgeHours.Should().BeNull();
        etat.Warning.Should().Contain("never been populated");
    }

    [Fact]
    public void The_threshold_is_a_boundary_not_a_suggestion()
    {
        var snapshot = new KnowledgeSnapshotInfo(Guid.NewGuid(), Maintenant.AddHours(-24), 10);

        KnowledgeFreshness.Describe(snapshot, Maintenant).Status
            .Should().Be(KnowledgeFreshness.Stale, "24 h pile bascule deja du cote perime");

        KnowledgeFreshness.Describe(snapshot, Maintenant, staleAfterHours: 48).Status
            .Should().Be(KnowledgeFreshness.Fresh, "le seuil est reglable, la regle ne l'est pas");
    }

    [Fact]
    public void A_write_since_the_snapshot_beats_the_age_however_recent()
    {
        // Le signal CERTAIN (#56 volet c). Un index de dix minutes est deja faux si D365ConsultantAgent a cree
        // une colonne entre-temps — c'est exactement ce qui s'est passe entre T2 et T6, a deux jours
        // d'ecart, et l'age seul l'aurait dit « probablement perime » plutot que « faux ».
        var etat = KnowledgeFreshness.Describe(
            new KnowledgeSnapshotInfo(Guid.NewGuid(), Maintenant.AddMinutes(-10), 6202),
            Maintenant, writeToolSince: "create_column");

        etat.Status.Should().Be(KnowledgeFreshness.Stale, "une ecriture posterieure l'emporte sur l'age");
        etat.Warning.Should().Contain("create_column", "nommer le tool dit CE QUI a change");
        etat.Warning.Should().Contain("D365ConsultantAgent changed", "c'est notre propre ecriture qui a perime l'index");
    }

    [Fact]
    public void Without_any_write_a_recent_snapshot_stays_fresh()
    {
        KnowledgeFreshness.Describe(
            new KnowledgeSnapshotInfo(Guid.NewGuid(), Maintenant.AddMinutes(-10), 6202),
            Maintenant, writeToolSince: null).Status
            .Should().Be(KnowledgeFreshness.Fresh, "sans ecriture, rien ne perime un index recent");
    }
}
