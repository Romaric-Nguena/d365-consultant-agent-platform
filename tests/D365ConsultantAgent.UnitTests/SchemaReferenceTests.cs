using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #84 — « ce code peut-il tourner ICI ? », la question que la chaîne ne posait nulle part.
///
/// <para>Le 10/08/2026, un plugin référençant <c>demo_totalttcdec</c> — colonne d'un <b>autre</b>
/// environnement — a traversé compilation, enregistrement, contrôle de dépendances et Solution
/// Checker sans qu'un seul contrôle bronche. Il aurait échoué à la première ligne de frais créée,
/// chez l'utilisateur final.</para>
/// </summary>
public class SchemaReferenceTests
{
    [Theory]
    [InlineData("contoso_expense")]
    [InlineData("demo_totalttcdec")]
    [InlineData("contoso_delai_relance")]
    [InlineData("new_annualrevenue2")]
    public void Ce_qui_a_la_FORME_d_un_nom_logique_est_retenu(string litteral)
    {
        SchemaReferenceScan.Candidates([litteral]).Should().ContainSingle()
            .Which.LogicalName.Should().Be(litteral);
    }

    [Theory]
    [InlineData("Note {0} : {1} ligne(s)")]          // un message de trace
    [InlineData("System.Text.Json")]                  // un type .NET
    [InlineData("https://contoso.crm4.dynamics.com")] // une URL
    [InlineData("Contoso_Expense")]                   // majuscules : pas un nom logique
    [InlineData("statecode")]                         // pas de prefixe : colonne plateforme
    [InlineData("_")]
    public void Ce_qui_n_en_a_pas_la_forme_est_ecarte(string litteral)
    {
        SchemaReferenceScan.Candidates([litteral]).Should().BeEmpty();
    }

    [Fact]
    public void Les_doublons_ne_sont_comptes_qu_une_fois()
    {
        // Un nom de colonne apparaît autant de fois qu'il est écrit : le signaler dix fois
        // noierait le seul qui compte.
        SchemaReferenceScan.Candidates(["contoso_expense", "contoso_expense", "demo_autrecolonne"])
            .Should().HaveCount(2);
    }

    [Fact]
    public void Les_chaines_d_une_VRAIE_assembly_se_lisent_sans_la_charger()
    {
        // On lit l'assembly de ces tests : elle contient forcement les litteraux ci-dessus, et on
        // la lit par ses metadonnees — jamais en la chargeant, ce qui serait dangereux pour du code
        // venu d'un client.
        var octets = File.ReadAllBytes(typeof(SchemaReferenceTests).Assembly.Location);

        var chaines = AssemblyStringLiterals.Read(octets);

        chaines.Should().Contain("demo_totalttcdec", "c'est un littéral de ce fichier de test");
        SchemaReferenceScan.Candidates(chaines).Select(r => r.LogicalName)
            .Should().Contain("contoso_expense");
    }

    [Fact]
    public void Un_contenu_qui_n_est_pas_une_assembly_ne_fait_pas_tomber_le_controle()
    {
        // Un paquet NuGet, un fichier tronqué : le contrôle se tait, il ne casse pas un déploiement.
        AssemblyStringLiterals.Read([1, 2, 3, 4]).Should().BeEmpty();
        AssemblyStringLiterals.Read([]).Should().BeEmpty();
    }

    private sealed class IndexFictif(params string[] noms) : IKnowledgeStore
    {
        public Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(
            KnowledgeSearchQuery query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<KnowledgeSearchHit>>(
                noms.Where(n => n.Contains(query.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    .Select(n => new KnowledgeSearchHit("column", n, null, null))
                    .ToList());

        public Task<KnowledgeSnapshotInfo> ReplaceSnapshotAsync(
            IReadOnlyList<KnowledgeComponentRecord> c, IReadOnlyCollection<string>? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<KnowledgeSnapshotInfo?> GetLatestSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult<KnowledgeSnapshotInfo?>(null);

        public Task<string?> GetComponentDefinitionAsync(
            string componentType, string name, string? parentTable = null, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private static byte[] AssemblyDeTest() => File.ReadAllBytes(typeof(SchemaReferenceTests).Assembly.Location);

    [Fact]
    public async Task Un_nom_INCONNU_dont_le_prefixe_VIT_dans_l_environnement_est_signale()
    {
        // C'est le cas du 10/08 : le préfixe demo_ existe bien ici, donc `demo_totalttcdec` était
        // censé être une colonne — elle n'existe simplement pas sur CET environnement.
        var checker = new SchemaReferenceChecker(new IndexFictif("demo_vatratedec", "contoso_expense"));

        var inconnus = await checker.UnknownReferencesAsync(AssemblyDeTest());

        inconnus.Should().Contain("demo_totalttcdec");
        inconnus.Should().NotContain("contoso_expense", "celui-là existe");
    }

    [Fact]
    public async Task Un_prefixe_INCONNU_de_l_environnement_ne_declenche_rien()
    {
        // Sans cette règle, toute chaîne ressemblant à un nom logique serait signalée — et
        // l'avertissement deviendrait du bruit qu'on apprend à ignorer.
        var checker = new SchemaReferenceChecker(new IndexFictif("autre_colonne"));

        var inconnus = await checker.UnknownReferencesAsync(AssemblyDeTest());

        inconnus.Should().NotContain("demo_totalttcdec");
        inconnus.Should().NotContain("contoso_expense");
    }

    [Fact]
    public async Task Un_index_VIDE_fait_TAIRE_le_controle()
    {
        // On ne peut alors rien affirmer sur ce que l'environnement contient, et affirmer quand
        // même serait pire que se taire : tout le code serait signalé comme inconnu.
        var checker = new SchemaReferenceChecker(new IndexFictif());

        (await checker.UnknownReferencesAsync(AssemblyDeTest())).Should().BeEmpty();
    }

    [Fact]
    public void L_avertissement_nomme_ce_qui_manque_et_dit_quoi_en_faire()
    {
        var message = SchemaReferenceChecker.Warning(["demo_totalttcdec", "demo_vatratedec"]);

        message.Should().Contain("demo_totalttcdec").And.Contain("demo_vatratedec");
        message.Should().Contain("being a string", "il faut dire POURQUOI la compilation n'a rien vu");
        message.Should().Contain("first run", "et ce qu'on risque en l'ignorant");
    }
}
