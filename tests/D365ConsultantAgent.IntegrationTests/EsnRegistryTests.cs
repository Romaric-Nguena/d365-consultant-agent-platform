using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-604 (ADR-006 étape 2) : l'ESN devient une **donnée**, plus une configuration d'hôte.
/// C'est le préalable à tout le multi-ESN — on ne peut pas router une base par ESN tant que
/// l'ESN n'existe pas comme entité. Ces tests couvrent l'annuaire, le rattachement des clients
/// et surtout la résolution par annuaire Entra, qui est le pivot : l'appelant ne déclare pas
/// son ESN, son jeton la désigne.
/// </summary>
[Collection("postgres")]
public class EsnRegistryTests
{
    private readonly PostgresContainerFixture _fixture;

    public EsnRegistryTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private EsnRegistry Registry() => new(_fixture.ConnectionString);

    [Fact]
    public async Task Creating_an_esn_is_idempotent()
    {
        var registry = Registry();
        var name = $"ESN-{Guid.NewGuid():N}"[..12];

        var first = await registry.UpsertAsync(name, "tid-1");
        var second = await registry.UpsertAsync(name);

        second.Id.Should().Be(first.Id, "replaying onboarding must not create a duplicate ESN");
        second.EntraTenantId.Should().Be("tid-1", "an omitted value must not erase what was set");
    }

    [Fact]
    public async Task An_esn_can_be_renamed_and_have_a_declared_value_cleared()
    {
        // UpsertAsync cannot do either: it keys on the name, and merges with COALESCE. A typo made
        // at onboarding used to be permanent, which is what made the ESN sheet worth building.
        var registry = Registry();
        var created = await registry.UpsertAsync($"ESN-{Guid.NewGuid():N}"[..12], "tid-typo", """{"a":1}""");

        var renamed = await registry.UpdateAsync(created.Id, "Contoso Services", entraTenantId: null, namingConventionsJson: null);

        renamed.Should().NotBeNull();
        renamed!.Id.Should().Be(created.Id, "renaming must not create a second ESN");
        renamed.ShortId.Should().Be(created.ShortId, "the number lives in every connector URL — it never moves");
        renamed.Name.Should().Be("Contoso Services");
        renamed.EntraTenantId.Should().BeNull("emptying the field means erase, not 'leave as is'");
        renamed.NamingConventionsJson.Should().BeNull();
    }

    [Fact]
    public async Task Updating_an_unknown_esn_reports_nothing_rather_than_creating_one()
    {
        (await Registry().UpdateAsync(Guid.NewGuid(), "Ghost", null, null)).Should().BeNull();
    }

    [Fact]
    public async Task Each_esn_gets_a_unique_short_id_resolvable_from_the_url()
    {
        // F-1001 (ADR-015) : ID public court (4 chiffres) attribué à l'onboarding, résoluble.
        var registry = Registry();
        var a = await registry.UpsertAsync($"esna{Guid.NewGuid():N}"[..12]);
        var b = await registry.UpsertAsync($"esnb{Guid.NewGuid():N}"[..12]);

        a.ShortId.Should().BeGreaterThanOrEqualTo(1000, "un ID court à 4 chiffres, jamais 0");
        b.ShortId.Should().NotBe(a.ShortId, "chaque ESN a un ID court distinct");

        var resolved = await registry.FindByShortIdAsync(a.ShortId);
        resolved.Should().NotBeNull();
        resolved!.Id.Should().Be(a.Id, "l'ID court de l'URL résout la bonne ESN");

        // Un upsert répété conserve l'ID court (ne le régénère pas).
        (await registry.UpsertAsync(a.Name)).ShortId.Should().Be(a.ShortId, "l'ID court est stable");

        (await registry.FindByShortIdAsync(999)).Should().BeNull("un ID inconnu ne résout rien");
    }

    [Fact]
    public async Task An_esn_carries_its_per_esn_resource_pointers()
    {
        // F-605 : coffre, conteneur et base par ESN — enregistrés à l'onboarding, relus tels quels,
        // et un upsert qui les omet ne les efface pas (COALESCE, comme le tid).
        var registry = Registry();
        var name = $"ESN-{Guid.NewGuid():N}"[..12];

        var created = await registry.UpsertAsync(name, "tid-res", namingConventionsJson: null,
            cancellationToken: default,
            keyVaultUri: "https://contoso-kv.vault.azure.net/",
            blobContainer: "contoso-artifacts",
            databaseName: "d365agent_esn_contoso");

        created.KeyVaultUri.Should().Be("https://contoso-kv.vault.azure.net/");
        created.BlobContainer.Should().Be("contoso-artifacts");
        created.DatabaseName.Should().Be("d365agent_esn_contoso");

        var reloaded = await registry.FindByNameAsync(name);
        reloaded!.KeyVaultUri.Should().Be("https://contoso-kv.vault.azure.net/");
        reloaded.BlobContainer.Should().Be("contoso-artifacts");
        reloaded.DatabaseName.Should().Be("d365agent_esn_contoso");

        // Un upsert qui n'en parle pas ne les efface pas.
        var again = await registry.UpsertAsync(name);
        again.KeyVaultUri.Should().Be("https://contoso-kv.vault.azure.net/", "an omitted pointer must not erase it");
        again.DatabaseName.Should().Be("d365agent_esn_contoso");
    }

    [Fact]
    public async Task An_env_resolves_from_esn_short_id_plus_code_and_is_unique_per_esn()
    {
        // F-1002 (ADR-015) : /mcp/{esnId}/{envCode} → schéma ; code unique PAR ESN.
        var registry = Registry();
        var manager = new TenantSchemaManager(_fixture.ConnectionString);
        var directory = new TenantRegistry(_fixture.ConnectionString);
        var suffix = Guid.NewGuid().ToString("N")[..6];

        var esnA = await registry.UpsertAsync($"a{suffix}");
        var esnB = await registry.UpsertAsync($"b{suffix}");
        var envA = $"ea{suffix}";
        var envA2 = $"ea2{suffix}";
        var envB = $"eb{suffix}";

        foreach (var (schema, esn) in new[] { (envA, esnA), (envA2, esnA), (envB, esnB) })
        {
            await manager.EnsureTenantAsync(schema);
            await directory.RegisterAsync(schema, schema);
            await registry.AttachTenantAsync(schema, esn.Id);
        }

        // Deux envs d'ESN A ; l'un prend le code "prod".
        await registry.SetEnvMetadataAsync(envA, "Prod", dataverseOrgId: "org-123");
        // Même code "prod" dans une AUTRE ESN → autorisé.
        await registry.SetEnvMetadataAsync(envB, "prod", null);

        (await registry.FindSchemaByEsnShortIdAndEnvCodeAsync(esnA.ShortId, "prod")).Should().Be(envA,
            "l'ID court de l'ESN + le code d'env résolvent le bon schéma");
        (await registry.FindSchemaByEsnShortIdAndEnvCodeAsync(esnB.ShortId, "prod")).Should().Be(envB,
            "le même code dans une autre ESN désigne un autre env");
        (await registry.FindSchemaByEsnShortIdAndEnvCodeAsync(esnA.ShortId, "nope")).Should().BeNull();

        // Un 2e env de la MÊME ESN qui réclame "prod" → violation d'unicité.
        var act = async () => await registry.SetEnvMetadataAsync(envA2, "prod", null);
        await act.Should().ThrowAsync<Npgsql.PostgresException>("(esn_id, env_code) est unique par ESN");
    }

    [Fact]
    public async Task An_esn_is_resolved_from_the_entra_directory_of_the_token()
    {
        var registry = Registry();
        var name = $"ESN-{Guid.NewGuid():N}"[..12];
        var tid = Guid.NewGuid().ToString();
        await registry.UpsertAsync(name, tid);

        var resolved = await registry.FindByEntraTenantAsync(tid);

        resolved.Should().NotBeNull();
        resolved!.Name.Should().Be(name);
    }

    [Fact]
    public async Task An_unknown_directory_resolves_to_nothing()
    {
        var resolved = await Registry().FindByEntraTenantAsync(Guid.NewGuid().ToString());

        resolved.Should().BeNull("an unrecognised directory must not fall back to some ESN");
    }

    [Fact]
    public async Task A_null_directory_resolves_to_nothing()
    {
        (await Registry().FindByEntraTenantAsync(null)).Should().BeNull(
            "an unauthenticated caller has no ESN — never a default one");
    }

    [Fact]
    public async Task Clients_are_listed_only_under_their_own_esn()
    {
        var registry = Registry();
        var manager = new TenantSchemaManager(_fixture.ConnectionString);
        var directory = new TenantRegistry(_fixture.ConnectionString);

        var alpha = await registry.UpsertAsync($"alpha{Guid.NewGuid():N}"[..12]);
        var beta = await registry.UpsertAsync($"beta{Guid.NewGuid():N}"[..12]);
        var alphaClient = $"c{Guid.NewGuid():N}"[..10];
        var betaClient = $"c{Guid.NewGuid():N}"[..10];

        foreach (var (schema, esn) in new[] { (alphaClient, alpha), (betaClient, beta) })
        {
            await manager.EnsureTenantAsync(schema);
            await directory.RegisterAsync(schema, schema);
            await registry.AttachTenantAsync(schema, esn.Id);
        }

        var alphaTenants = await registry.ListTenantSchemasAsync(alpha.Id);

        alphaTenants.Should().Contain(alphaClient);
        alphaTenants.Should().NotContain(betaClient,
            "an ESN administrator must never see a competitor's clients");
    }

    [Fact]
    public async Task Usage_records_carry_the_caller_identity()
    {
        // Alerte #5 / O9 : sans utilisateur sur les compteurs, on ne sait facturer qu'au ticket.
        var schema = $"u{Guid.NewGuid():N}"[..10];
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);

        await using var db = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, schema));
        var caller = new RequestCallerContext { UserId = "oid-42", UserName = "consultant@esn.example" };
        var recorder = new UsageRecorder(db, TimeProvider.System, caller);

        await recorder.RecordAsync(UsageKind.WriteToolCall, 1, "call", workItemId: "WI-1");

        var stored = db.UsageRecords.Single();
        stored.UserId.Should().Be("oid-42");
        stored.UserName.Should().Be("consultant@esn.example");
    }

    [Fact]
    public async Task An_unauthenticated_caller_leaves_usage_unattributed()
    {
        var schema = $"a{Guid.NewGuid():N}"[..10];
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);

        await using var db = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, schema));
        var recorder = new UsageRecorder(db, TimeProvider.System, new AnonymousCallerContext());

        await recorder.RecordAsync(UsageKind.WriteToolCall, 1, "call");

        db.UsageRecords.Single().UserId.Should().BeNull(
            "we record « unattributed » rather than inventing a user");
    }
}
