using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// La liste des clients de la console ouvrait un <c>DbContext</c> et une connexion PAR client pour
/// lire un seul booléen. Sur la base hébergée (Burstable, un cœur) chaque ligne affichée coûtait un
/// aller-retour réseau, et l'écran mettait des dizaines de secondes à venir (signalé le 27/07).
/// Ces tests couvrent la lecture groupée qui remplace ces N requêtes.
/// </summary>
[Collection("postgres")]
public class TenantSuspensionFlagsTests
{
    private readonly PostgresContainerFixture _fixture;

    public TenantSuspensionFlagsTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Suspension_flags_come_back_for_every_client_at_once()
    {
        var registry = new TenantRegistry(_fixture.ConnectionString);
        var manager = new TenantSchemaManager(_fixture.ConnectionString);
        var running = $"r{Guid.NewGuid():N}"[..10];
        var stopped = $"s{Guid.NewGuid():N}"[..10];

        foreach (var (schema, suspend) in new[] { (running, false), (stopped, true) })
        {
            await manager.EnsureTenantAsync(schema);
            await registry.RegisterAsync(schema, schema);
            await using var db = new ControlPlaneDbContext(
                ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, schema));
            await new ClientProfileRepository(db).UpsertAsync(
                new ClientProfile { Name = schema, IsSuspended = suspend });
        }

        var flags = await registry.GetSuspensionFlagsAsync([running, stopped]);

        flags[running].Should().BeFalse();
        flags[stopped].Should().BeTrue("a suspended client must still read as suspended in the list");
    }

    [Fact]
    public async Task A_client_without_a_profile_table_does_not_break_the_whole_list()
    {
        // A tenant registered but not migrated yet: the union must skip it rather than fail, or a
        // single half-created client would blank the entire Clients screen.
        var registry = new TenantRegistry(_fixture.ConnectionString);
        var manager = new TenantSchemaManager(_fixture.ConnectionString);
        var healthy = $"h{Guid.NewGuid():N}"[..10];
        var bare = $"b{Guid.NewGuid():N}"[..10];

        await manager.EnsureTenantAsync(healthy);
        await registry.RegisterAsync(healthy, healthy);
        await registry.RegisterAsync(bare, bare);

        var flags = await registry.GetSuspensionFlagsAsync([healthy, bare]);

        flags.Should().ContainKey(healthy);
        flags.Should().NotContainKey(bare, "no profile table means no flag — not an exception");
    }

    [Fact]
    public async Task An_invalid_schema_name_is_refused_before_reaching_SQL()
    {
        // Schema names are interpolated (an SQL identifier cannot be parameterised), so validation
        // is the guard rail. It must fire before the query is built, not after.
        var registry = new TenantRegistry(_fixture.ConnectionString);

        var act = () => registry.GetSuspensionFlagsAsync(["public\"; DROP TABLE ff_tenant; --"]);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task No_client_means_no_query_and_no_result()
    {
        (await new TenantRegistry(_fixture.ConnectionString).GetSuspensionFlagsAsync([]))
            .Should().BeEmpty();
    }
}
