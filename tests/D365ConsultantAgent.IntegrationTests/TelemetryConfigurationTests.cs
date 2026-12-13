using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Mcp;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-901 n'a **jamais rien émis en production** : le code testait la clé hiérarchique
/// <c>ApplicationInsights:ConnectionString</c>, alors qu'App Service pose le réglage sous le nom
/// **plat** <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c> — que la configuration .NET ne traduit pas
/// (seul <c>__</c> devient <c>:</c>). La condition était donc fausse sur l'instance déployée,
/// <c>NullToolTelemetrySink</c> était retenu, et la table <c>AppEvents</c> est restée vide 30 jours
/// alors qu'un ticket complet avait été déroulé.
///
/// <para>Ce test verrouille les deux formes : c'est précisément le genre de défaut qu'on ne voit
/// pas, puisque tout fonctionne — silencieusement.</para>
/// </summary>
public class TelemetryConfigurationTests
{
    private static IToolTelemetrySink SinkFor(params (string Key, string Value)[] settings)
    {
        var overrides = settings.ToDictionary(s => s.Key, s => (string?)s.Value);
        // Une chaîne de connexion syntaxiquement valide suffit : rien n'est émis pendant le test.
        var app = McpAppFactory.BuildHttpApp([], overrides);
        return app.Services.GetRequiredService<IToolTelemetrySink>();
    }

    private const string ConnectionString = "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://example.invalid/";

    [Fact]
    public void The_flat_app_service_setting_enables_telemetry()
    {
        // La forme réellement posée par App Service — celle qui était ignorée.
        SinkFor(
            ("ConnectionStrings:ControlPlane", "Host=localhost;Database=x;Username=x;Password=x"),
            ("APPLICATIONINSIGHTS_CONNECTION_STRING", ConnectionString))
            .Should().NotBeOfType<NullToolTelemetrySink>(
                "c'est la clé qu'App Service pose : l'ignorer rendait F-901 muet en production");
    }

    [Fact]
    public void The_hierarchical_setting_still_enables_telemetry()
    {
        // Forme utilisée en développement (user-secrets, appsettings) : ne pas la casser.
        SinkFor(
            ("ConnectionStrings:ControlPlane", "Host=localhost;Database=x;Username=x;Password=x"),
            ("ApplicationInsights:ConnectionString", ConnectionString))
            .Should().NotBeOfType<NullToolTelemetrySink>();
    }

    [Fact]
    public void Without_any_connection_string_telemetry_stays_off()
    {
        // Dev local sans App Insights : pas de télémétrie, et surtout pas d'échec au démarrage.
        SinkFor(("ConnectionStrings:ControlPlane", "Host=localhost;Database=x;Username=x;Password=x"))
            .Should().BeOfType<NullToolTelemetrySink>();
    }
}
