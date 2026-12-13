using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Le journal d'audit portait un champ <c>Actor</c> depuis la première migration, rempli à un seul
/// endroit (<c>record_approval</c>) : il savait *quoi*, *quand* et *sur quel ticket*, mais **pas
/// *qui***, et la console affichait une colonne « acteur » systématiquement vide.
///
/// C'est d'autant plus nécessaire que D365ConsultantAgent écrit dans le Dataverse du client sous une identité
/// applicative **unique** (décision du 27/07) : l'audit natif du client ne montre qu'un compte
/// technique, donc ce journal est la seule source capable de dire qui a agi.
/// </summary>
[Collection("postgres")]
public class ActionLogActorTests
{
    private sealed class Caller : ICallerContext
    {
        public string? UserId { get; init; }

        public string? AppId { get; init; }

        public string? UserName { get; init; }

        public string? EntraTenantId => null;
    }

    private readonly PostgresContainerFixture _fixture;

    public ActionLogActorTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<ControlPlaneDbContext> ProvisionedAsync(string schema)
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);
        return new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, schema));
    }

    private static ActionLogEntry Entry(string? actor = null) => new()
    {
        RunId = Guid.NewGuid(),
        WorkItemId = "WI-4200",
        ToolName = "create_column",
        Actor = actor,
    };

    [Fact]
    public async Task A_signed_in_consultant_is_named_in_every_entry()
    {
        var schema = $"a{Guid.NewGuid():N}"[..10];
        await using var db = await ProvisionedAsync(schema);
        var caller = new Caller { UserName = "marie@esn.example", UserId = "oid-42" };

        var written = await new ActionLogStore(db, caller).AppendAsync(Entry());

        written.Actor.Should().Be("marie@esn.example (oid-42)",
            "six months later, a human rereading the journal needs a name, not only an opaque id");
    }

    [Fact]
    public async Task An_application_token_is_recorded_as_a_machine_rather_than_a_person()
    {
        // Limite connue du connecteur à secret d'application : aucune personne derrière l'appel.
        // Nommer le connecteur vaut mieux que laisser vide — cela distingue « machine » de
        // « non attribué », deux situations très différentes à l'audit.
        var schema = $"b{Guid.NewGuid():N}"[..10];
        await using var db = await ProvisionedAsync(schema);
        var caller = new Caller { AppId = "10000000-0000-4000-8000-0faf6640509b" };

        var written = await new ActionLogStore(db, caller).AppendAsync(Entry());

        written.Actor.Should().Be("app:10000000-0000-4000-8000-0faf6640509b");
    }

    [Fact]
    public async Task An_unauthenticated_caller_stays_unattributed_rather_than_invented()
    {
        var schema = $"c{Guid.NewGuid():N}"[..10];
        await using var db = await ProvisionedAsync(schema);

        var written = await new ActionLogStore(db).AppendAsync(Entry());

        written.Actor.Should().BeNull("'unattributed' is information — a made-up actor would be a lie");
    }

    [Fact]
    public async Task An_actor_carried_by_the_entry_is_never_overwritten()
    {
        // record_approval nomme la personne qui a approuvé, qui n'est pas forcément celle qui exécute.
        var schema = $"d{Guid.NewGuid():N}"[..10];
        await using var db = await ProvisionedAsync(schema);
        var caller = new Caller { UserName = "executant@esn.example", UserId = "oid-7" };

        var written = await new ActionLogStore(db, caller).AppendAsync(Entry(actor: "responsable@client.example"));

        written.Actor.Should().Be("responsable@client.example");
    }
}
