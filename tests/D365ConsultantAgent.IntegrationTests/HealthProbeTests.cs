using System.Net;
using System.Text.Json;
using D365ConsultantAgent.AdminApi;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// La sonde <c>/healthz</c> est le chemin qu'Azure App Service interroge (<c>healthCheckPath</c>)
/// pour décider si l'instance reçoit du trafic.
///
/// <para>Découvert le 29/07/2026 en répétant une restauration de la base de contrôle : avec une
/// base injoignable, la sonde répondait <c>ok</c>. L'application était donc déclarée saine, gardait
/// son trafic et n'alertait personne, pendant qu'aucun endpoint ne pouvait servir. Le seul signal
/// auquel on se fie pendant un incident était précisément celui qui mentait.</para>
///
/// <para>Ces tests couvrent les deux sens, car une sonde qui ne sait pas dire non ne vaut rien.</para>
/// </summary>
[Collection("postgres")]
public class HealthProbeTests
{
    private readonly PostgresContainerFixture _fixture;

    public HealthProbeTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> ProbeAsync(string connectionString)
    {
        var app = AdminApiFactory.BuildApp([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:ControlPlane"] = connectionString,
            ["D365ConsultantAgent:Console:AuthMode"] = "DevAuth",
        });
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();

        try
        {
            var baseUrl = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };

            var response = await client.GetAsync("/healthz");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return (response.StatusCode, document.RootElement.Clone());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_reachable_control_plane_reports_healthy()
    {
        var (status, body) = await ProbeAsync(_fixture.ConnectionString);

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("status").GetString().Should().Be("ok");
        body.GetProperty("database").GetString().Should().Be("ok");
    }

    [Fact]
    public async Task An_unreachable_control_plane_reports_degraded()
    {
        // Un port où personne n'écoute : c'est exactement ce que voit l'application pendant une
        // restauration, ou quand la base est arrêtée.
        var (status, body) = await ProbeAsync(
            "Host=127.0.0.1;Port=59999;Database=absent;Username=none;Password=none;Timeout=2");

        status.Should().Be(HttpStatusCode.ServiceUnavailable,
            "c'est le 503 qui sort l'instance de la rotation et fait remonter l'incident");
        body.GetProperty("status").GetString().Should().Be("degraded");
        body.GetProperty("database").GetString().Should().Be("unreachable");
    }

    [Fact]
    public async Task The_failure_reason_never_leaks_the_connection_string()
    {
        // La sonde est anonyme (exclue d'Easy Auth) : elle nomme le type d'échec, jamais l'hôte,
        // la base ou les identifiants.
        var (_, body) = await ProbeAsync(
            "Host=127.0.0.1;Port=59999;Database=secret_db;Username=admin_user;Password=hunter2;Timeout=2");

        var payload = body.GetRawText();
        payload.Should().NotContain("secret_db").And.NotContain("admin_user").And.NotContain("hunter2");
        body.GetProperty("reason").GetString().Should().NotBeNullOrWhiteSpace();
    }
}
