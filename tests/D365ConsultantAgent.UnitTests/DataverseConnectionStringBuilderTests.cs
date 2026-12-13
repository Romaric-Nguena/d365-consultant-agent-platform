using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class DataverseConnectionStringBuilderTests
{
    private static DataverseConnectionOptions ClientSecretOptions() => new()
    {
        Url = "https://acme-dev.crm4.dynamics.com",
        AuthMode = DataverseAuthMode.ClientSecret,
        ClientId = "8f7e0d2a-1111-2222-3333-444455556666",
        ClientSecret = "s3cret-value",
    };

    private static DataverseConnectionOptions UsernamePasswordOptions() => new()
    {
        Url = "https://acme-dev.crm4.dynamics.com",
        AuthMode = DataverseAuthMode.UsernamePassword,
        Username = "svc-d365agent@acme.onmicrosoft.com",
        Password = "P@ssw0rd!",
    };

    [Fact]
    public void Client_secret_mode_builds_an_app_registration_connection_string()
    {
        var cs = DataverseConnectionStringBuilder.Build(ClientSecretOptions());

        cs.Should().Contain("AuthType=ClientSecret")
            .And.Contain("Url=https://acme-dev.crm4.dynamics.com")
            .And.Contain("ClientId=8f7e0d2a-1111-2222-3333-444455556666")
            .And.Contain("ClientSecret=s3cret-value");
    }

    [Theory]
    [InlineData(DataverseAuthMode.ClientSecret)]
    [InlineData(DataverseAuthMode.UsernamePassword)]
    public void Every_connection_requires_its_own_instance(DataverseAuthMode mode)
    {
        // Isolation multi-tenant (F-701) : sans RequireNewInstance=true, ServiceClient réutilise une
        // connexion de son cache statique de processus et peut renvoyer l'environnement d'un AUTRE
        // tenant. Ce garde-fou empêche que le réglage repasse un jour à false.
        var options = mode == DataverseAuthMode.ClientSecret ? ClientSecretOptions() : UsernamePasswordOptions();

        var cs = DataverseConnectionStringBuilder.Build(options);

        cs.Should().Contain("RequireNewInstance=true")
            .And.NotContain("RequireNewInstance=false");
    }

    [Fact]
    public void Username_password_mode_builds_a_service_account_connection_string()
    {
        var cs = DataverseConnectionStringBuilder.Build(UsernamePasswordOptions());

        cs.Should().Contain("AuthType=OAuth")
            .And.Contain("Username=svc-d365agent@acme.onmicrosoft.com")
            .And.Contain("Password=P@ssw0rd!")
            .And.Contain($"ClientId={DataverseConnectionStringBuilder.DefaultPublicClientId}")
            .And.Contain("LoginPrompt=Never");
    }

    [Fact]
    public void Username_password_mode_honours_a_custom_public_client()
    {
        var options = UsernamePasswordOptions();
        options.ClientId = "custom-client-id";
        options.RedirectUri = "app://custom";

        var cs = DataverseConnectionStringBuilder.Build(options);

        cs.Should().Contain("ClientId=custom-client-id").And.Contain("RedirectUri=app://custom");
    }

    [Fact]
    public void Secrets_containing_separators_are_quoted()
    {
        var options = ClientSecretOptions();
        options.ClientSecret = "se;cret=with'quote";

        var cs = DataverseConnectionStringBuilder.Build(options);

        cs.Should().Contain("ClientSecret='se;cret=with''quote'");
    }

    [Theory]
    [InlineData(DataverseAuthMode.ClientSecret)]
    [InlineData(DataverseAuthMode.UsernamePassword)]
    public void Missing_credentials_for_the_selected_mode_are_refused(DataverseAuthMode mode)
    {
        var options = new DataverseConnectionOptions
        {
            Url = "https://acme-dev.crm4.dynamics.com",
            AuthMode = mode,
        };

        var act = () => DataverseConnectionStringBuilder.Build(options);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Missing_url_is_refused()
    {
        var options = ClientSecretOptions();
        options.Url = " ";

        var act = () => DataverseConnectionStringBuilder.Build(options);

        act.Should().Throw<ArgumentException>().WithMessage("*Url*");
    }
}
