using D365ConsultantAgent.ControlPlane;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Proposition #29 : la suspension par **client** (F-401) coupe un environnement ; celle-ci coupe
/// **tous** ceux d'une organisation d'un seul geste — impayé, fin de contrat, incident de sécurité.
///
/// <para>F-803 n'avait volontairement pas livré cet interrupteur : un drapeau affiché mais que
/// personne ne fait respecter serait cosmétique et trompeur. Ces tests couvrent la donnée ; la
/// lecture par la garde d'écriture est couverte séparément, côté MCP.</para>
/// </summary>
[Collection("postgres")]
public class EsnSuspensionTests
{
    private readonly PostgresContainerFixture _fixture;

    public EsnSuspensionTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private EsnRegistry Registry() => new(_fixture.ConnectionString);

    private async Task<(EsnInfo Esn, string Schema)> ArrangeAsync()
    {
        var registry = Registry();
        var esn = await registry.UpsertAsync($"org-{Guid.NewGuid():N}"[..12]);
        var schema = $"s{Guid.NewGuid():N}"[..10];
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);
        await new TenantRegistry(_fixture.ConnectionString).RegisterAsync(schema, schema);
        await registry.AttachTenantAsync(schema, esn.Id);
        return (esn, schema);
    }

    [Fact]
    public async Task A_new_organisation_is_active()
    {
        var (esn, schema) = await ArrangeAsync();

        esn.IsSuspended.Should().BeFalse("une organisation qu'on vient d'onboarder doit pouvoir travailler");
        (await Registry().IsEsnSuspendedForTenantAsync(schema)).Should().BeFalse();
    }

    [Fact]
    public async Task Suspending_the_organisation_cuts_every_environment_it_owns()
    {
        // C'est tout l'intérêt par rapport à la suspension par client : un seul geste, pas un par
        // environnement.
        var registry = Registry();
        var esn = await registry.UpsertAsync($"org-{Guid.NewGuid():N}"[..12]);
        var schemas = new List<string>();
        foreach (var _ in Enumerable.Range(0, 3))
        {
            var schema = $"s{Guid.NewGuid():N}"[..10];
            await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);
            await new TenantRegistry(_fixture.ConnectionString).RegisterAsync(schema, schema);
            await registry.AttachTenantAsync(schema, esn.Id);
            schemas.Add(schema);
        }

        (await registry.SetSuspendedAsync(esn.Id, true)).Should().BeTrue();

        foreach (var schema in schemas)
        {
            (await registry.IsEsnSuspendedForTenantAsync(schema)).Should().BeTrue($"{schema} appartient à l'organisation suspendue");
        }
    }

    [Fact]
    public async Task Resuming_gives_the_environments_back()
    {
        // Réversible : une suspension pour impayé se lève au paiement, sans réonboarder.
        var (esn, schema) = await ArrangeAsync();
        var registry = Registry();

        await registry.SetSuspendedAsync(esn.Id, true);
        await registry.SetSuspendedAsync(esn.Id, false);

        (await registry.IsEsnSuspendedForTenantAsync(schema)).Should().BeFalse();
    }

    [Fact]
    public async Task Suspending_one_organisation_leaves_the_others_alone()
    {
        var registry = Registry();
        var (suspendue, schemaSuspendu) = await ArrangeAsync();
        var (_, schemaVoisin) = await ArrangeAsync();

        await registry.SetSuspendedAsync(suspendue.Id, true);

        (await registry.IsEsnSuspendedForTenantAsync(schemaSuspendu)).Should().BeTrue();
        (await registry.IsEsnSuspendedForTenantAsync(schemaVoisin)).Should().BeFalse(
            "suspendre une organisation ne doit jamais atteindre les autres");
    }

    [Fact]
    public async Task An_environment_without_an_organisation_is_never_reported_as_suspended()
    {
        // Refuser ici serait une régression : un environnement non rattaché n'a pas d'organisation
        // à suspendre.
        var schema = $"s{Guid.NewGuid():N}"[..10];
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);
        await new TenantRegistry(_fixture.ConnectionString).RegisterAsync(schema, schema);

        (await Registry().IsEsnSuspendedForTenantAsync(schema)).Should().BeFalse();
    }

    [Fact]
    public async Task Suspending_an_unknown_organisation_reports_nothing_rather_than_succeeding()
    {
        (await Registry().SetSuspendedAsync(Guid.NewGuid(), true)).Should().BeFalse();
    }
}
