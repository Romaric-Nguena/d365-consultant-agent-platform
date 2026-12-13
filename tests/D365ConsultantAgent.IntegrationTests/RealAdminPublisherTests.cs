using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using D365ConsultantAgent.AdminApi;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Query;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-401 (arbitrage #6) on the real environment: publisher created from the AdminApi,
/// added to the tenant whitelist, visible in the environment. Console operation only.
/// </summary>
[Collection("postgres")]
[Trait("Category", "RequiresDataverse")]
public class RealAdminPublisherTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private HttpClient _admin = new();
    private DataverseConnectionOptions _options = null!;

    public RealAdminPublisherTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _options = DataverseTestConfiguration.Load();
        _app = AdminApiFactory.BuildApp(
            [],
            new Dictionary<string, string?>
            {
                ["D365ConsultantAgent:Console:AuthMode"] = "DevAuth",
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["Dataverse:Url"] = _options.Url,
                ["Dataverse:AuthMode"] = _options.AuthMode.ToString(),
                ["Dataverse:ClientId"] = _options.ClientId,
                ["Dataverse:ClientSecret"] = _options.ClientSecret,
                ["Dataverse:Username"] = _options.Username,
                ["Dataverse:Password"] = _options.Password,
                ["Dataverse:TenantId"] = _options.TenantId,
            });
        _app.Urls.Add("http://127.0.0.1:0");
        await _app.StartAsync();
        var url = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _admin = new HttpClient { BaseAddress = new Uri(url) };
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Publisher_created_from_the_console_joins_env_and_whitelist()
    {
        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var uniqueName = $"fftpub{suffix}";
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(_options));
        client.IsReady.Should().BeTrue(client.LastError);

        try
        {
            (await _admin.PostAsJsonAsync("/api/tenants", new
            {
                schema = $"pub_{suffix}", displayName = $"Pub {suffix}",
            })).StatusCode.Should().Be(HttpStatusCode.Created);

            var created = await _admin.PostAsJsonAsync($"/api/tenants/pub_{suffix}/publishers", new
            {
                uniqueName, friendlyName = $"D365ConsultantAgent Pub {suffix}", prefix = $"fp{suffix[..2]}",
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

            // In the environment.
            using var gateway = new ServiceClientDataverseGateway(_options);
            (await gateway.ListPublishersAsync()).Should().Contain(p => p.UniqueName == uniqueName);

            // In the tenant whitelist, and default when none was set.
            var profile = await _admin.GetFromJsonAsync<JsonElement>($"/api/tenants/pub_{suffix}/profile");
            profile.GetProperty("allowedPublishersJson").GetString().Should().Contain(uniqueName);
            profile.GetProperty("defaultPublisher").GetString().Should().Be(uniqueName);
        }
        finally
        {
            try
            {
                var query = new QueryExpression("publisher")
                {
                    ColumnSet = new ColumnSet("publisherid"),
                    Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, uniqueName) } },
                };
                var record = client.RetrieveMultiple(query).Entities.FirstOrDefault();
                if (record is not null)
                {
                    client.Delete("publisher", record.Id);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
