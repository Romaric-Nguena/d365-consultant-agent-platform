using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp.Tenancy;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-701 : les deux briques du routage par tenant, prouvées sur PostgreSQL.
/// <list type="bullet">
/// <item>Le rattachement identité → tenant (une identité mène à SON tenant ; une identité
/// inconnue ou nulle → rien, l'appelant retombe alors sur le tenant par défaut = zéro régression).</item>
/// <item>La source de connexion lit bien la connexion propre du tenant, et retourne <c>null</c>
/// quand il n'en a pas (repli sur la config d'instance = zéro régression).</item>
/// </list>
/// </summary>
[Collection("postgres")]
public class TenantRoutingTests
{
    private readonly PostgresContainerFixture _fixture;

    public TenantRoutingTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    // --- Identité → tenant ---------------------------------------------------------------

    [Fact]
    public async Task An_identity_resolves_to_its_mapped_tenant()
    {
        var map = new IdentityTenantMap(_fixture.ConnectionString);
        var tenant = $"t{Guid.NewGuid():N}"[..10];
        var identity = $"oid-{Guid.NewGuid()}";

        await map.MapAsync(identity, tenant);

        (await map.ResolveTenantAsync(identity)).Should().Be(tenant);
    }

    [Fact]
    public async Task An_unmapped_or_null_identity_resolves_to_nothing()
    {
        var map = new IdentityTenantMap(_fixture.ConnectionString);

        (await map.ResolveTenantAsync($"unknown-{Guid.NewGuid()}")).Should().BeNull(
            "an unmapped identity must fall back to the default tenant, not be guessed");
        (await map.ResolveTenantAsync(null)).Should().BeNull(
            "an unauthenticated caller (no identity) keeps the pre-F-701 default-tenant behaviour");
    }

    /// <summary>
    /// #80 — un consultant sert PLUSIEURS clients, et c'est la definition de la TMA.
    ///
    /// <para>Ce test affirmait l'inverse jusqu'au 05/08/2026 : « a remap replaces the previous
    /// tenant ». Il figeait le defaut au lieu de le contester — rattacher une identite a un second
    /// client la detachait du premier, pendant que la console annoncait « ajout reussi ». Le
    /// consultant ne l'aurait decouvert qu'en voyant ses tools refuses sur un client ou il
    /// travaillait la veille.</para>
    /// </summary>
    [Fact]
    public async Task An_identity_serves_several_clients_at_once()
    {
        var map = new IdentityTenantMap(_fixture.ConnectionString);
        var identity = $"oid-{Guid.NewGuid()}";
        var premier = $"a{Guid.NewGuid():N}"[..10];
        var second = $"b{Guid.NewGuid():N}"[..10];

        await map.MapAsync(identity, premier);
        await map.MapAsync(identity, second);

        (await map.ListTenantsAsync(identity)).Should().BeEquivalentTo([premier, second],
            "ajouter un client ne doit jamais en retirer un autre");
        (await map.IsAttachedAsync(identity, premier)).Should().BeTrue();
        (await map.IsAttachedAsync(identity, second)).Should().BeTrue();
    }

    [Fact]
    public async Task Attaching_twice_to_the_same_client_is_harmless()
    {
        // Rejeu d'un onboarding : l'ajout doit rester idempotent, pas lever ni dupliquer.
        var map = new IdentityTenantMap(_fixture.ConnectionString);
        var identity = $"oid-{Guid.NewGuid()}";
        var schema = $"c{Guid.NewGuid():N}"[..10];

        await map.MapAsync(identity, schema);
        await map.MapAsync(identity, schema);

        (await map.ListTenantsAsync(identity)).Should().ContainSingle();
    }

    [Fact]
    public async Task Detaching_from_one_client_leaves_the_others_intact()
    {
        // Le defaut symetrique : `UnmapAsync` effacait TOUTES les lignes d'une identite. Retirer un
        // acces depuis la fiche d'un client coupait le consultant de tous ses autres clients.
        var map = new IdentityTenantMap(_fixture.ConnectionString);
        var identity = $"oid-{Guid.NewGuid()}";
        var garde = $"d{Guid.NewGuid():N}"[..10];
        var retire = $"e{Guid.NewGuid():N}"[..10];

        await map.MapAsync(identity, garde);
        await map.MapAsync(identity, retire);
        await map.UnmapAsync(identity, retire);

        (await map.ListTenantsAsync(identity)).Should().ContainSingle().Which.Should().Be(garde);
        (await map.IsAttachedAsync(identity, retire)).Should().BeFalse();
    }

    [Fact]
    public async Task A_single_attachment_still_resolves_on_its_own()
    {
        // Zero regression : le cas d'un consultant mono-client, de loin le plus frequent, doit
        // continuer de fonctionner sans rien designer.
        var map = new IdentityTenantMap(_fixture.ConnectionString);
        var identity = $"oid-{Guid.NewGuid()}";
        var schema = $"f{Guid.NewGuid():N}"[..10];

        await map.MapAsync(identity, schema);

        (await map.ResolveTenantAsync(identity)).Should().Be(schema);
    }

    [Fact]
    public async Task Several_attachments_resolve_to_nothing_rather_than_to_one_at_random()
    {
        // Rendre l'un des deux servirait le consultant sur un client AU HASARD, sans erreur. Null
        // oblige l'appelant a demander lequel — c'est ce que fait le middleware, qui repond alors
        // 400 en nommant les environnements.
        var map = new IdentityTenantMap(_fixture.ConnectionString);
        var identity = $"oid-{Guid.NewGuid()}";

        await map.MapAsync(identity, $"g{Guid.NewGuid():N}"[..10]);
        await map.MapAsync(identity, $"h{Guid.NewGuid():N}"[..10]);

        (await map.ResolveTenantAsync(identity)).Should().BeNull(
            "un client choisi au hasard est pire qu'un refus explicite");
    }

    // --- Précédence de résolution dans le middleware -------------------------------------

    private async Task<string> ResolveAsync(IdentityTenantMap map, string? userId, string? appId)
    {
        var middleware = new TenantResolutionMiddleware(_ => Task.CompletedTask);
        var tenantContext = new RequestTenantContext();
        var caller = new RequestCallerContext { UserId = userId, AppId = appId };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["D365ConsultantAgent:DefaultTenant"] = "e2e" })
            .Build();

        await middleware.InvokeAsync(new DefaultHttpContext(), tenantContext, caller, map,
            new EsnRegistry(_fixture.ConnectionString), configuration);
        return tenantContext.TenantSchema;
    }

    // --- Tenancy par le chemin /mcp/{esnId}/{envCode} + rattachement (F-1003, ADR-015) --------

    private async Task<(int Status, string Tenant, string Path)> ResolvePathAsync(
        string path, string? callerOid = null, string? callerAppId = null, string? callerTid = null, bool federated = false)
    {
        var middleware = new TenantResolutionMiddleware(_ => Task.CompletedTask);
        var tenantContext = new RequestTenantContext();
        var caller = new RequestCallerContext { UserId = callerOid, AppId = callerAppId, EntraTenantId = callerTid };
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["D365ConsultantAgent:DefaultTenant"] = "e2e",
                ["D365ConsultantAgent:Federated:Enabled"] = federated ? "true" : "false",
            })
            .Build();

        await middleware.InvokeAsync(http, tenantContext, caller,
            new IdentityTenantMap(_fixture.ConnectionString), new EsnRegistry(_fixture.ConnectionString), configuration);
        return (http.Response.StatusCode, tenantContext.TenantSchema, http.Request.Path.Value ?? "");
    }

    private async Task<(int EsnShortId, string EnvCode, string Schema, string Tid)> SeedEsnWithEnvAsync(string envCode = "prod")
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var tid = $"tid-{suffix}";
        var schema = $"cli{suffix}";

        var esns = new EsnRegistry(_fixture.ConnectionString);
        var esn = await esns.UpsertAsync($"esn{suffix}", entraTenantId: tid);
        await new TenantRegistry(_fixture.ConnectionString).RegisterAsync(schema, "Client " + suffix);
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);
        await esns.AttachTenantAsync(schema, esn.Id);
        await esns.SetEnvMetadataAsync(schema, envCode, dataverseOrgId: null);
        return (esn.ShortId, EnvCode.Normalize(envCode), schema, tid);
    }

    [Fact]
    public async Task A_path_routes_to_the_env_when_the_identity_is_rattached()
    {
        var (esnId, env, schema, _) = await SeedEsnWithEnvAsync();
        var oid = $"oid-{Guid.NewGuid()}";
        await new IdentityTenantMap(_fixture.ConnectionString).MapAsync(oid, schema);

        var (status, resolved, rewritten) = await ResolvePathAsync($"/mcp/{esnId}/{env}", callerOid: oid);

        status.Should().Be(200, "l'identité de l'appelant est rattachée à cet env");
        resolved.Should().Be(schema);
        rewritten.Should().Be("/mcp", "le chemin est réécrit pour que le handler MCP le traite");
    }

    [Fact]
    public async Task A_connector_appid_rattached_to_the_env_is_authorized()
    {
        var (esnId, env, schema, _) = await SeedEsnWithEnvAsync();
        var appId = $"app-{Guid.NewGuid()}";
        await new IdentityTenantMap(_fixture.ConnectionString).MapAsync(appId, schema);

        var (status, resolved, _) = await ResolvePathAsync($"/mcp/{esnId}/{env}", callerAppId: appId);

        status.Should().Be(200, "un connecteur dédié rattaché à l'env est autorisé");
        resolved.Should().Be(schema);
    }

    [Fact]
    public async Task A_path_is_forbidden_when_no_identity_is_rattached()
    {
        var (esnId, env, _, _) = await SeedEsnWithEnvAsync();

        var (status, resolved, _) = await ResolvePathAsync($"/mcp/{esnId}/{env}", callerOid: $"oid-stranger-{Guid.NewGuid()}");

        status.Should().Be(403, "le chemin sélectionne, mais aucune identité rattachée n'autorise");
        resolved.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_path_is_not_found_when_the_env_does_not_exist_under_that_esn()
    {
        var (esnId, _, _, _) = await SeedEsnWithEnvAsync();

        var (status, _, _) = await ResolvePathAsync($"/mcp/{esnId}/nope", callerOid: "whoever");

        status.Should().Be(404, "un env inconnu sous cette ESN n'est pas révélé");
    }

    [Fact]
    public async Task An_unknown_esn_id_is_not_found()
    {
        var (status, _, _) = await ResolvePathAsync("/mcp/9998/prod", callerOid: "whoever");

        status.Should().Be(404, "un ID d'ESN inconnu n'est pas révélé");
    }

    [Fact]
    public async Task The_optional_federated_mode_authorizes_by_tid()
    {
        var (esnId, env, schema, tid) = await SeedEsnWithEnvAsync();

        // Aucun rattachement d'identité ; mode fédéré activé + tid de l'ESN propriétaire.
        var (status, resolved, _) = await ResolvePathAsync($"/mcp/{esnId}/{env}", callerTid: tid, federated: true);

        status.Should().Be(200, "en mode fédéré, le tid de l'ESN propriétaire autorise");
        resolved.Should().Be(schema);
    }

    [Fact]
    public async Task A_dedicated_connector_routes_all_its_traffic_by_appid()
    {
        // Connecteur dédié (F-701) : aucun oud d'utilisateur rattaché, mais l'appId du connecteur
        // l'est → tout son trafic part sur l'environnement voulu, sans gérer chaque testeur.
        var map = new IdentityTenantMap(_fixture.ConnectionString);
        var tenant = $"k{Guid.NewGuid():N}"[..10];
        var connectorAppId = $"app-{Guid.NewGuid()}";
        await map.MapAsync(connectorAppId, tenant);

        (await ResolveAsync(map, userId: $"unmapped-{Guid.NewGuid()}", appId: connectorAppId))
            .Should().Be(tenant);
    }

    [Fact]
    public async Task A_nominative_identity_wins_over_the_connector()
    {
        // L'oid rattaché prime sur l'appId : un testeur visé individuellement va sur SON tenant,
        // même s'il passe par un connecteur rattaché ailleurs.
        var map = new IdentityTenantMap(_fixture.ConnectionString);
        var userTenant = $"u{Guid.NewGuid():N}"[..10];
        var connectorTenant = $"c{Guid.NewGuid():N}"[..10];
        var userId = $"oid-{Guid.NewGuid()}";
        var connectorAppId = $"app-{Guid.NewGuid()}";
        await map.MapAsync(userId, userTenant);
        await map.MapAsync(connectorAppId, connectorTenant);

        (await ResolveAsync(map, userId, connectorAppId)).Should().Be(userTenant);
    }

    [Fact]
    public async Task No_mapping_anywhere_falls_back_to_the_default_tenant()
    {
        var map = new IdentityTenantMap(_fixture.ConnectionString);

        (await ResolveAsync(map, userId: $"x-{Guid.NewGuid()}", appId: $"y-{Guid.NewGuid()}"))
            .Should().Be("e2e", "unknown identity and connector keep the pre-F-701 default-tenant behaviour");
    }

    // --- Source de connexion du tenant courant -------------------------------------------

    [Fact]
    public async Task The_source_returns_the_tenants_own_connection_or_null()
    {
        var withConnection = $"c{Guid.NewGuid():N}"[..10];
        var without = $"c{Guid.NewGuid():N}"[..10];
        var manager = new TenantSchemaManager(_fixture.ConnectionString);
        await manager.EnsureTenantAsync(withConnection);
        await manager.EnsureTenantAsync(without);

        const string connectionsJson = """{"dataverse":{"url":"https://client2.crm.dynamics.com","authMode":"ClientSecret","clientId":"cid","tenantId":"tid","secretRef":"Dataverse:Client2Secret"}}""";
        await using (var db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, withConnection)))
        {
            await new ClientProfileRepository(db).UpsertAsync(new ClientProfile
            {
                Name = "Client 2",
                ConnectionsJson = connectionsJson,
            });
        }

        // Profil sans connexion propre : la source doit renvoyer null → repli config d'instance.
        await using (var db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, without)))
        {
            await new ClientProfileRepository(db).UpsertAsync(new ClientProfile { Name = "Sans connexion" });
        }

        await using (var db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, withConnection)))
        {
            new CurrentTenantConnectionSource(db).GetConnectionsJson()
                .Should().Contain("client2.crm.dynamics.com");
        }

        await using (var db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, without)))
        {
            new CurrentTenantConnectionSource(db).GetConnectionsJson()
                .Should().BeNull("no own connection → the Dataverse layer falls back to instance config");
        }
    }
}
