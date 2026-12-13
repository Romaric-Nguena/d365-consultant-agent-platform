using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>Loads the Dataverse test environment settings (user-secrets or environment variables).</summary>
internal static class DataverseTestConfiguration
{
    public static DataverseConnectionOptions Load()
    {
        var configuration = new ConfigurationBuilder()
            .AddUserSecrets<RealDataverseGatewayTests>(optional: true)
            .AddEnvironmentVariables()
            .Build();

        var options = configuration.GetSection(DataverseConnectionOptions.SectionName).Get<DataverseConnectionOptions>();
        options.Should().NotBeNull("configure the 'Dataverse' section (user-secrets or env vars) before running RequiresDataverse tests");
        options!.Url.Should().NotBeNullOrWhiteSpace();
        return options;
    }
}
