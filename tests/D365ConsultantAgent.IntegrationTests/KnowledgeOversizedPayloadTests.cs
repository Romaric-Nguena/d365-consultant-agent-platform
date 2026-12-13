using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Knowledge;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Proposition #44 — garde de taille sur les definitions indexees.
///
/// <para>La recherche calcule <c>to_tsvector</c> <b>par ligne, a chaque requete</b>. PostgreSQL
/// refuse au-dela de 1 048 575 octets (« string is too long for tsvector »). Ce n'est donc pas la
/// ligne trop grosse qui echouerait : c'est <b>toute la recherche</b>, tous types de composants
/// confondus. Un seul flux volumineux chez un client rendrait l'index inutilisable, et le symptome
/// ne designerait pas le coupable.</para>
///
/// <para>Ce test insere volontairement une charge demesuree et verifie que la recherche continue de
/// repondre. C'est la vraie propriete a tenir — la troncature n'est que le moyen.</para>
/// </summary>
[Collection("postgres")]
public class KnowledgeOversizedPayloadTests : IAsyncLifetime
{
    private const string Tenant = "kn_oversized";

    private readonly PostgresContainerFixture _fixture;
    private ControlPlaneDbContext? _db;
    private KnowledgeStore? _store;

    public KnowledgeOversizedPayloadTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        _db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));
        _store = new KnowledgeStore(_db, TimeProvider.System);
    }

    public async Task DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    /// <summary>Mots tous distincts : c'est ce qui fait grossir un tsvector, pas la longueur brute.</summary>
    private static string ManyDistinctWords(int count) =>
        string.Join(' ', Enumerable.Range(0, count).Select(i => $"jeton{i:D7}"));

    [Fact]
    public async Task A_single_oversized_component_does_not_break_search_for_the_others()
    {
        // ~2 Mo de mots distincts : au-dela de la limite de PostgreSQL. Sans garde en amont, la
        // requete de recherche entiere partirait en erreur.
        var enorme = ManyDistinctWords(210_000);
        enorme.Length.Should().BeGreaterThan(1_048_575, "la charge doit reellement depasser la limite");

        await _store!.ReplaceSnapshotAsync(
        [
            new KnowledgeComponentRecord("flow", "Flux demesure", "Flux demesure", "cts_invoice",
                $$"""{"name":"Flux demesure","definition":"{{enorme}}"}"""),
            new KnowledgeComponentRecord("table", "cts_invoice", "Invoice", null,
                """{"logicalName":"cts_invoice","columns":[{"logicalName":"cts_delay"}]}"""),
        ]);

        var act = async () => await _store.SearchAsync(new KnowledgeSearchQuery(Text: "cts_delay"));

        var hits = await act.Should().NotThrowAsync(
            "une seule ligne demesuree ne doit pas rendre l'index inutilisable pour tout le monde");
        hits.Which.Should().Contain(h => h.Name == "cts_invoice");
    }

    [Fact]
    public async Task A_column_mentioned_beyond_the_indexing_window_is_still_found()
    {
        // La fenetre `to_tsvector` est bornee a 256 ko. Si la recall s'arretait la, un flux
        // volumineux qui touche une colonne tard dans sa definition deviendrait INVISIBLE — et
        // l'agent conclurait « aucun flux ne touche cette colonne », ce qui est pire que pas de
        // reponse du tout. ILIKE, lui, balaie toute la charge : ce test le prouve.
        var remplissage = ManyDistinctWords(60_000);
        remplissage.Length.Should().BeGreaterThan(256_000, "la colonne doit tomber APRES la fenetre indexee");

        await _store!.ReplaceSnapshotAsync(
        [
            new KnowledgeComponentRecord("flow", "Flux tardif", "Flux tardif", "cts_invoice",
                $$"""{"name":"Flux tardif","definition":"{{remplissage}} cts_montanttardif"}"""),
        ]);

        var hits = await _store.SearchAsync(new KnowledgeSearchQuery(Text: "cts_montanttardif"));

        hits.Should().ContainSingle().Which.Name.Should().Be("Flux tardif",
            "une correspondance au-dela de la fenetre indexee reste trouvee par la branche ILIKE");
    }

    [Fact]
    public async Task Search_still_answers_when_every_component_is_oversized()
    {
        // Cas limite : ce n'est pas une ligne isolee, c'est le cas d'un client dont les flux sont
        // tous volumineux.
        await _store!.ReplaceSnapshotAsync(
            Enumerable.Range(0, 3)
                .Select(i => new KnowledgeComponentRecord(
                    "flow", $"Flux {i}", $"Flux {i}", "cts_invoice",
                    $$"""{"name":"Flux {{i}}","definition":"{{ManyDistinctWords(210_000)}}"}"""))
                .ToList());

        var act = async () => await _store.SearchAsync(new KnowledgeSearchQuery(ComponentType: "flow"));

        (await act.Should().NotThrowAsync()).Which.Should().HaveCount(3);
    }
}
