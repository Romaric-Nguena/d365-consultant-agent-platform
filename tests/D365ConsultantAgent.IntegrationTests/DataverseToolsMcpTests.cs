using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp;
using D365ConsultantAgent.Mcp.Tenancy;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-007 tool wiring without a real environment: the gateway is stubbed (real Dataverse tests
/// are marked RequiresDataverse and run manually). Verifies the publisher payload (prefixes,
/// default-publisher flag) and the clean-error + ActionLog path on connection failure.
/// </summary>
[Collection("postgres")]
public class DataverseToolsMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public bool Fail { get; set; }

        public override Task<DataverseEnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            return Task.FromResult(new DataverseEnvironmentInfo(
                Guid.Parse("11111111-2222-3333-4444-555555555555"),
                "Acme Dev",
                "acmedev",
                "https://acme-dev.crm4.dynamics.com",
                "9.2.24.1",
                Guid.NewGuid()));
        }

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            return Task.FromResult<IReadOnlyList<DataversePublisher>>(
            [
                new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme Publisher", "cts", false),
                new DataversePublisher(Guid.NewGuid(), "DefaultPublisheracmedev", "Default Publisher", "new", true),
            ]);
        }

        private void ThrowIfFailing()
        {
            if (Fail)
            {
                throw new DataverseGatewayException(
                    "Dataverse environment 'https://acme-dev.crm4.dynamics.com' refused the connection (ClientSecret): invalid client secret");
            }
        }
    }

    private const string Tenant = "mcp_dv";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public DataverseToolsMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
            },
            services => services.AddSingleton<IDataverseGateway>(_gateway));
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

    private async Task<McpClient> CreateClientAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string>
            {
                [TenantResolutionMiddleware.TenantHeaderName] = Tenant,
            },
        });
        return await McpClient.CreateAsync(transport);
    }

    [Fact]
    public async Task List_publishers_returns_prefixes_and_flags_the_default_publisher()
    {
        _gateway.Fail = false;
        await using var client = await CreateClientAsync();

        var result = await client.CallToolAsync("list_publishers");

        result.IsError.Should().NotBe(true);
        var publishers = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().First().Text).RootElement;
        publishers.GetArrayLength().Should().Be(2);
        publishers[0].GetProperty("prefix").GetString().Should().Be("cts");
        publishers[0].GetProperty("isDataverseDefault").GetBoolean().Should().BeFalse();
        publishers[1].GetProperty("isDataverseDefault").GetBoolean().Should().BeTrue("invariant I8 needs the default publisher flagged");
    }

    [Fact]
    public async Task Get_environment_info_answers()
    {
        _gateway.Fail = false;
        await using var client = await CreateClientAsync();

        var result = await client.CallToolAsync("get_environment_info");

        result.IsError.Should().NotBe(true);
        result.Content.OfType<TextContentBlock>().First().Text.Should().Contain("acmedev");
    }

    [Fact]
    public async Task Invalid_credentials_yield_a_clean_mcp_error_and_an_actionlog_entry()
    {
        _gateway.Fail = true;
        await using var client = await CreateClientAsync();

        var result = await client.CallToolAsync("list_publishers");

        result.IsError.Should().BeTrue();
        result.Content.OfType<TextContentBlock>().First().Text
            .Should().Contain("invalid client secret", "the error must be actionable, not a raw exception");

        await using var db = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));
        var entry = (await new ActionLogStore(db).GetByRunAsync(Guid.Empty))
            .Should().Contain(e => e.ToolName == "list_publishers" && e.Outcome == ActionOutcome.Error).Subject;
        entry.PayloadJson.Should().Contain("invalid client secret");
    }
}
