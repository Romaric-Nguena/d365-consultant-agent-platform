using System.Net.Http.Json;
using System.Text.Json;
using D365ConsultantAgent.AdminApi;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-1006 (option A) : à l'onboarding, la console **invite** l'admin d'une ESN puis le **rattache**
/// aussitôt à l'ESN (F-1005). En mode automatique (Graph), l'oid revient et le rattachement est créé ;
/// en mode manuel (défaut, aucun droit), la console rend la marche à suivre sans rien rattacher.
/// </summary>
[Collection("postgres")]
public class EsnAdminInviteTests : IAsyncLifetime
{
    private sealed class StubInviter : IEsnAdminInviter
    {
        public Task<EsnAdminInvite> InviteAsync(string email, CancellationToken ct = default) =>
            Task.FromResult(new EsnAdminInvite(
                Oid: $"oid-{email}", RedeemUrl: "https://redeem.example", Automated: true, Note: null, RoleAssigned: true));
    }

    /// <summary>Invitation réussie mais rôle NON assigné — le cas vécu en réel (AADSTS50105).</summary>
    private sealed class RolelessInviter : IEsnAdminInviter
    {
        public Task<EsnAdminInvite> InviteAsync(string email, CancellationToken ct = default) =>
            Task.FromResult(new EsnAdminInvite(
                Oid: $"oid-{email}", RedeemUrl: null, Automated: true,
                Note: "rôle non assigné — AADSTS50105", RoleAssigned: false));
    }

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public EsnAdminInviteTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _app = AdminApiFactory.BuildApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Console:AuthMode"] = "DevAuth", // éditeur d'office → on teste la logique d'invitation
            },
            services => services.AddSingleton<IEsnAdminInviter>(new StubInviter()));
        _app.Urls.Add("http://127.0.0.1:0");
        await _app.StartAsync();
        _baseUrl = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private sealed record EsnCreated(Guid Id);
    private sealed record IdentityRow(string IdentityId, string? DisplayName);

    [Fact]
    public async Task Inviting_an_esn_admin_rattaches_the_returned_identity_to_the_esn()
    {
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var email = $"admin-{suffix}@esn.example";

        var esn = (await (await client.PostAsJsonAsync("/api/esn", new { name = $"ESN-{suffix}" }))
            .Content.ReadFromJsonAsync<EsnCreated>())!;

        using var response = await client.PostAsJsonAsync($"/api/esn/{esn.Id}/invite", new { email });
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("automated").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("oid").GetString().Should().Be($"oid-{email}");
        doc.RootElement.GetProperty("roleAssigned").GetBoolean().Should().BeTrue(
            "sans rôle assigné l'invité ne peut pas se connecter (AADSTS50105)");

        // Le rattachement identité → ESN est créé dans la foulée (F-1005).
        var identities = await client.GetFromJsonAsync<List<IdentityRow>>($"/api/esn/{esn.Id}/identities");
        identities.Should().ContainSingle(i => i.IdentityId == $"oid-{email}" && i.DisplayName == email);
    }

    [Fact]
    public async Task An_invite_without_a_role_is_reported_not_silently_broken()
    {
        // Vécu en réel le 22/07/2026 : l'invité accepte, puis se fait refuser (AADSTS50105) parce
        // que la console exige un rôle assigné (F-603). Le rattachement doit quand même être créé,
        // mais l'appelant DOIT être averti — jamais un invité bloqué en silence.
        var app = AdminApiFactory.BuildApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Console:AuthMode"] = "DevAuth",
            },
            services => services.AddSingleton<IEsnAdminInviter>(new RolelessInviter()));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            var suffix = Guid.NewGuid().ToString("N")[..6];
            var esn = (await (await client.PostAsJsonAsync("/api/esn", new { name = $"ESN-{suffix}" }))
                .Content.ReadFromJsonAsync<EsnCreated>())!;

            using var response = await client.PostAsJsonAsync($"/api/esn/{esn.Id}/invite", new { email = $"a-{suffix}@esn.example" });
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("roleAssigned").GetBoolean().Should().BeFalse();
            doc.RootElement.GetProperty("note").GetString().Should().NotBeNullOrWhiteSpace(
                "l'échec d'assignation doit remonter une marche à suivre, pas passer inaperçu");

            var identities = await client.GetFromJsonAsync<List<IdentityRow>>($"/api/esn/{esn.Id}/identities");
            identities.Should().ContainSingle("le rattachement identité→ESN est créé même sans rôle");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_manual_default_invites_nobody_and_maps_nothing()
    {
        // App SANS stub → ManualEsnAdminInviter par défaut.
        var app = AdminApiFactory.BuildApp([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
            ["D365ConsultantAgent:Console:AuthMode"] = "DevAuth",
        });
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            var suffix = Guid.NewGuid().ToString("N")[..6];
            var esn = (await (await client.PostAsJsonAsync("/api/esn", new { name = $"ESN-{suffix}" }))
                .Content.ReadFromJsonAsync<EsnCreated>())!;

            using var response = await client.PostAsJsonAsync($"/api/esn/{esn.Id}/invite", new { email = $"x-{suffix}@esn.example" });
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("automated").GetBoolean().Should().BeFalse("aucun droit Graph → mode manuel");
            doc.RootElement.GetProperty("note").GetString().Should().NotBeNullOrWhiteSpace("la marche à suivre est rendue");

            var identities = await client.GetFromJsonAsync<List<IdentityRow>>($"/api/esn/{esn.Id}/identities");
            identities.Should().BeEmpty("en mode manuel, aucun rattachement n'est créé sans oid");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
