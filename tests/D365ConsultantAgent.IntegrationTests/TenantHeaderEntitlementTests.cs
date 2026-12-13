using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Mcp.Tenancy;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #63 — l'en-tête <c>X-D365ConsultantAgent-Tenant</c> ne donne aucun droit, il ne peut qu'en <b>désigner</b>
/// un déjà acquis.
///
/// <para><b>Le défaut.</b> Trouvé le 30/07/2026 sur le serveur hébergé, en cherchant tout autre
/// chose. L'en-tête était pris au mot : une identité authentifiée mais rattachée à <b>aucun</b>
/// environnement a lu l'environnement Dataverse d'un client en posant une seule ligne d'en-tête.
/// Le chemin d'URL applique pourtant correctement le modèle d'ADR-015 — « le chemin sélectionne, le
/// rattachement autorise » — mais la voie historique le court-circuitait entièrement.</para>
///
/// <para><b>Ce que ces tests figent.</b> Qu'un appelant authentifié ne peut nommer que le tenant
/// auquel il est rattaché ; qu'un authentifié sans rattachement est refusé plutôt que servi le
/// tenant d'instance ; et qu'un appelant <b>sans identité</b> — développement local — garde le
/// comportement d'origine, puisqu'il n'y a alors aucun droit à contourner.</para>
/// </summary>
[Collection("postgres")]
public class TenantHeaderEntitlementTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _schema = string.Empty;
    private string _oid = string.Empty;

    public TenantHeaderEntitlementTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        _schema = $"hd{suffix}";
        _oid = $"oid-{suffix}";
        await new TenantRegistry(_fixture.ConnectionString).RegisterAsync(_schema, "Header entitlement");
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(_schema);
        await new IdentityTenantMap(_fixture.ConnectionString).MapAsync(_oid, _schema);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<(int Status, string? Tenant)> InvokeAsync(string? header, string? oid, bool authenticated)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Response.Body = new MemoryStream();
        if (header is not null)
        {
            context.Request.Headers[TenantResolutionMiddleware.TenantHeaderName] = header;
        }

        if (authenticated)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", oid ?? "inconnu")], "Test"));
        }

        var tenantContext = new RequestTenantContext();
        var caller = new RequestCallerContext { UserId = oid };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["D365ConsultantAgent:DefaultTenant"] = "instance" })
            .Build();

        var reached = false;
        var middleware = new TenantResolutionMiddleware(_ => { reached = true; return Task.CompletedTask; });
        await middleware.InvokeAsync(
            context, tenantContext, caller,
            new IdentityTenantMap(_fixture.ConnectionString),
            new EsnRegistry(_fixture.ConnectionString),
            configuration);

        return (context.Response.StatusCode, reached ? tenantContext.TenantSchema : null);
    }

    [Fact]
    public async Task An_authenticated_caller_cannot_name_a_tenant_they_are_not_attached_to()
    {
        // Le defaut exact, reproduit : une identite rattachee a rien nomme le schema d'un client.
        var (status, tenant) = await InvokeAsync(header: _schema, oid: "oid-etranger", authenticated: true);

        status.Should().Be(StatusCodes.Status403Forbidden);
        tenant.Should().BeNull("la requete ne doit pas atteindre la suite du pipeline");
    }

    [Fact]
    public async Task An_authenticated_caller_may_name_the_tenant_they_are_attached_to()
    {
        var (status, tenant) = await InvokeAsync(header: _schema, oid: _oid, authenticated: true);

        status.Should().Be(StatusCodes.Status200OK);
        tenant.Should().Be(_schema, "l'en-tete DESIGNE un droit acquis, il ne l'accorde pas");
    }

    [Fact]
    public async Task An_authenticated_caller_without_any_attachment_is_refused_not_given_the_instance_tenant()
    {
        // Sans ce refus, un consultant non rattache serait servi le client par defaut de l'instance.
        var (status, tenant) = await InvokeAsync(header: null, oid: "oid-etranger", authenticated: true);

        status.Should().Be(StatusCodes.Status403Forbidden);
        tenant.Should().BeNull();
    }

    [Fact]
    public async Task A_caller_without_any_identity_keeps_the_local_development_behaviour()
    {
        // DevAuth : aucune revendication, donc aucun droit a contourner. C'est l'usage d'origine
        // de l'en-tete, et le casser rendrait le developpement local impraticable.
        var (statusHeader, tenantHeader) = await InvokeAsync(header: _schema, oid: null, authenticated: false);
        statusHeader.Should().Be(StatusCodes.Status200OK);
        tenantHeader.Should().Be(_schema);

        var (statusDefault, tenantDefault) = await InvokeAsync(header: null, oid: null, authenticated: false);
        statusDefault.Should().Be(StatusCodes.Status200OK);
        tenantDefault.Should().Be("instance");
    }
}
