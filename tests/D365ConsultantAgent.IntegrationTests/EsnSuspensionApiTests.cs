using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using D365ConsultantAgent.AdminApi;
using D365ConsultantAgent.ControlPlane;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Proposition #41 — le <b>contrat HTTP que la console consomme</b> pour la suspension d'une
/// organisation.
///
/// <para>La donnée et la garde d'écriture étaient déjà couvertes (<see cref="EsnSuspensionTests"/>
/// et <c>AdminApiTests</c>), et pourtant la fonction était inutilisable : la console ne pouvait ni
/// afficher qu'une organisation était suspendue, ni la suspendre. Le maillon manquant n'était pas
/// le comportement mais l'<b>exposition</b> — c'est donc précisément ce que ces tests figent, pour
/// qu'un futur remaniement de la réponse `/api/esns` casse ici plutôt qu'à l'écran.</para>
/// </summary>
[Collection("postgres")]
public class EsnSuspensionApiTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public EsnSuspensionApiTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _app = AdminApiFactory.BuildApp([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
            // Mode réel : la suspension est réservée à l'éditeur, c'est cette frontière qu'on teste.
            ["D365ConsultantAgent:Console:AuthMode"] = "EasyAuth",
        });
        _app.Urls.Add("http://127.0.0.1:0");
        await _app.StartAsync();
        _baseUrl = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private HttpClient Client(string role)
    {
        var claims = new object[] { new { typ = "roles", val = role }, new { typ = "name", val = "test" } };
        var header = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { auth_typ = "aad", claims })));

        var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        client.DefaultRequestHeaders.Add(EasyAuthPrincipal.HeaderName, header);
        return client;
    }

    private async Task<Guid> AnOrganisationAsync() =>
        (await new EsnRegistry(_fixture.ConnectionString).UpsertAsync($"org-{Guid.NewGuid():N}"[..12])).Id;

    private static async Task<JsonElement> OrganisationAsync(HttpClient client, Guid id)
    {
        var body = await client.GetStringAsync("/api/esns");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.EnumerateArray()
            .Single(e => e.GetProperty("id").GetGuid() == id)
            .Clone();
    }

    [Fact]
    public async Task The_directory_says_whether_an_organisation_is_suspended()
    {
        // C'est CE champ que la console lit pour afficher son badge et savoir quel bouton proposer.
        // Sans lui, la suspension restait invisible : les environnements refusaient toute écriture
        // sans qu'aucun écran ne dise pourquoi.
        using var editor = Client(ConsoleRoles.D365ConsultantAgentAdmin);
        var id = await AnOrganisationAsync();

        (await OrganisationAsync(editor, id)).GetProperty("isSuspended").GetBoolean()
            .Should().BeFalse("une organisation qu'on vient d'onboarder travaille");

        (await editor.PostAsync($"/api/esns/{id}/suspend", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await OrganisationAsync(editor, id)).GetProperty("isSuspended").GetBoolean()
            .Should().BeTrue("l'annuaire doit refléter la suspension, pas seulement la base");
    }

    [Fact]
    public async Task Resuming_is_visible_in_the_directory_too()
    {
        using var editor = Client(ConsoleRoles.D365ConsultantAgentAdmin);
        var id = await AnOrganisationAsync();

        (await editor.PostAsync($"/api/esns/{id}/suspend", null)).EnsureSuccessStatusCode();
        (await editor.PostAsync($"/api/esns/{id}/resume", null)).EnsureSuccessStatusCode();

        (await OrganisationAsync(editor, id)).GetProperty("isSuspended").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task An_organisation_admin_cannot_lift_a_suspension_decided_by_the_editor()
    {
        // La console n'affiche le bouton qu'à l'éditeur, mais l'interface n'est pas une protection :
        // un appel direct doit être refusé aussi. Une suspension pour impayé ou incident ne se lève
        // pas par celui qu'elle vise.
        using var editor = Client(ConsoleRoles.D365ConsultantAgentAdmin);
        using var orgAdmin = Client(ConsoleRoles.EsnAdmin);
        var id = await AnOrganisationAsync();
        (await editor.PostAsync($"/api/esns/{id}/suspend", null)).EnsureSuccessStatusCode();

        (await orgAdmin.PostAsync($"/api/esns/{id}/resume", null)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);

        (await OrganisationAsync(editor, id)).GetProperty("isSuspended").GetBoolean()
            .Should().BeTrue("le refus doit laisser la suspension en place");
    }

    [Fact]
    public async Task A_consultant_cannot_suspend_an_organisation()
    {
        using var consultant = Client(ConsoleRoles.EsnConsultant);
        var id = await AnOrganisationAsync();

        (await consultant.PostAsync($"/api/esns/{id}/suspend", null)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Suspending_an_unknown_organisation_answers_not_found()
    {
        using var editor = Client(ConsoleRoles.D365ConsultantAgentAdmin);

        (await editor.PostAsync($"/api/esns/{Guid.NewGuid()}/suspend", null)).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }
}
