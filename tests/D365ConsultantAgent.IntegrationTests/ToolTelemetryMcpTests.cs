using System.Collections.Concurrent;
using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Mcp;
using D365ConsultantAgent.Mcp.Telemetry;
using FluentAssertions;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using D365ConsultantAgent.Mcp.Tenancy;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-901 : chaque appel de tool produit un événement de télémétrie **corrélable** (tenant → ticket
/// → run), quelle que soit l'issue — succès, refus de gouvernance, échec — et l'échantillonnage du
/// trafic nominal est **configurable** sans jamais perdre les anomalies.
/// </summary>
[Collection("postgres")]
public class ToolTelemetryMcpTests : IAsyncLifetime
{
    private const string Tenant = "mcp_telemetry";

    private sealed class CapturingSink : IToolTelemetrySink
    {
        public ConcurrentBag<ToolCallTelemetry> Events { get; } = [];

        public void Record(ToolCallTelemetry telemetry) => Events.Add(telemetry);
    }

    private readonly PostgresContainerFixture _fixture;
    private readonly CapturingSink _sink = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public ToolTelemetryMcpTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?> { ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString },
            services => services.AddSingleton<IToolTelemetrySink>(_sink));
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

    private async Task<McpClient> CreateClientAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        return await McpClient.CreateAsync(transport);
    }

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().First().Text;

    [Fact]
    public async Task Every_tool_call_emits_a_correlable_event_whatever_the_outcome()
    {
        await using var client = await CreateClientAsync();

        // 1. Lecture (succès) — porte le tenant.
        await client.CallToolAsync("get_server_info", new Dictionary<string, object?>());

        // 2. start_run (succès) — porte le ticket.
        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-901",
        }))).RootElement.GetProperty("runId").GetString()!;

        // 3. Écriture refusée par la gate I2 (planHash manquant) — porte le run et compte comme REFUS.
        var refusedRunId = Guid.NewGuid().ToString();
        (await client.CallToolAsync("create_table", new Dictionary<string, object?>
        {
            ["runId"] = refusedRunId,
        })).IsError.Should().BeTrue();

        _sink.Events.Should().OnlyContain(e => e.Tenant == Tenant, "chaque événement est rattaché au client courant");
        _sink.Events.Should().OnlyContain(e => e.LatencyMs >= 0, "chaque appel est chronométré");

        var read = _sink.Events.Should().ContainSingle(e => e.Tool == "get_server_info").Subject;
        read.Outcome.Should().Be(ToolCallOutcome.Success);

        var start = _sink.Events.Should().ContainSingle(e => e.Tool == "start_run").Subject;
        start.Outcome.Should().Be(ToolCallOutcome.Success);
        start.WorkItemId.Should().Be("WI-901", "corrélation ticket");

        var refused = _sink.Events.Should().ContainSingle(e => e.Tool == "create_table").Subject;
        refused.Outcome.Should().Be(ToolCallOutcome.Refused, "la télémétrie englobe la gate et voit ses refus");
        refused.RunId.Should().Be(refusedRunId, "corrélation run, même sur un refus");
    }

    // --- Échantillonnage configurable, anomalies toujours conservées (F-901/F-902) --------------

    private sealed class StubChannel : ITelemetryChannel
    {
        public List<ITelemetry> Sent { get; } = [];
        public bool? DeveloperMode { get; set; }
        public string EndpointAddress { get; set; } = string.Empty;
        public void Send(ITelemetry item) => Sent.Add(item);
        public void Flush() { }
        public void Dispose() { }
    }

    [Fact]
    public void Sampling_drops_routine_successes_but_never_refusals()
    {
        var channel = new StubChannel();
        using var config = new TelemetryConfiguration
        {
            TelemetryChannel = channel,
            ConnectionString = "InstrumentationKey=00000000-0000-0000-0000-000000000000",
        };
        var sink = new ApplicationInsightsToolTelemetrySink(new TelemetryClient(config), successSamplingPercentage: 0);

        for (var i = 0; i < 20; i++)
        {
            sink.Record(new ToolCallTelemetry("read", Tenant, null, null, null, null, null, null, ToolCallOutcome.Success, 1));
        }

        sink.Record(new ToolCallTelemetry("create_table", Tenant, null, null, null, null, "run-1", "WI-901", ToolCallOutcome.Refused, 2));

        channel.Sent.Should().OnlyContain(t => ((EventTelemetry)t).Properties["outcome"] == "Refused",
            "à 0 % d'échantillonnage les succès disparaissent, mais tout refus passe (signal de sécurité, F-902)");
        channel.Sent.Should().ContainSingle();
    }
}
