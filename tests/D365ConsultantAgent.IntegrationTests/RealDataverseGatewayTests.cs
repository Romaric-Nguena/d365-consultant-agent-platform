using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Manual tests against the configured Dataverse Dev environment (orientation O7).
/// Excluded by default: dotnet test --filter "Category!=RequiresDataverse".
/// Configuration via user-secrets of this test project or environment variables:
/// Dataverse:Url, Dataverse:AuthMode, then ClientId/ClientSecret or Username/Password.
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealDataverseGatewayTests
{
    private static DataverseConnectionOptions LoadOptions() => DataverseTestConfiguration.Load();

    [Fact]
    public async Task Get_environment_info_returns_the_dev_organization()
    {
        using var gateway = new ServiceClientDataverseGateway(LoadOptions());

        var info = await gateway.GetEnvironmentInfoAsync();

        info.OrganizationId.Should().NotBeEmpty();
        info.UniqueName.Should().NotBeNullOrWhiteSpace();
        info.CallerId.Should().NotBeEmpty();
    }

    [Fact]
    public async Task List_publishers_returns_publishers_with_prefixes()
    {
        using var gateway = new ServiceClientDataverseGateway(LoadOptions());

        var publishers = await gateway.ListPublishersAsync();

        publishers.Should().NotBeEmpty();
        // System publishers may have no customization prefix; customization publishers must.
        publishers.Should().Contain(p => !string.IsNullOrWhiteSpace(p.Prefix), "customization publishers carry a prefix");
        publishers.Should().Contain(p => p.IsDataverseDefault, "every environment has its default publisher");
    }

    [Fact]
    public async Task Invalid_credentials_surface_as_a_clean_gateway_exception()
    {
        var options = LoadOptions();
        options.AuthMode = DataverseAuthMode.ClientSecret;
        options.ClientId = Guid.NewGuid().ToString();
        options.ClientSecret = "definitely-wrong-secret";

        using var gateway = new ServiceClientDataverseGateway(options);
        var act = () => gateway.GetEnvironmentInfoAsync();

        (await act.Should().ThrowAsync<DataverseGatewayException>())
            .Which.Message.Should().Contain(options.Url);
    }
}
