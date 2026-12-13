using D365ConsultantAgent.Mcp;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-602 : la liste d'audiences acceptées est ce qui empêche qu'un jeton émis pour une autre API
/// soit rejoué contre le serveur MCP. Elle doit couvrir ce qu'Entra émet réellement — le client id
/// de la ressource — sans jamais s'élargir à une audience générique.
/// </summary>
public class McpAuthAudienceTests
{
    private const string ServerUrl = "https://d365agent-mcp.example.net";
    private const string ClientId = "87ac90a5-1cd6-4208-8e19-4adeac0bb2a2";

    [Fact]
    public void The_client_id_is_accepted_because_that_is_what_Entra_actually_issues()
    {
        var audiences = McpAppFactory.BuildValidAudiences(ClientId, ServerUrl);

        audiences.Should().Contain(ClientId,
            "a v2 Entra token carries the resource client id in 'aud' — omitting it rejected valid tokens on 19/07/2026");
        audiences.Should().Contain($"api://{ClientId}", "v1 tokens use the api:// form");
        audiences.Should().Contain(ServerUrl, "the resource identifier announced in the metadata stays valid");
    }

    [Fact]
    public void A_token_minted_for_another_api_has_no_matching_audience()
    {
        var audiences = McpAppFactory.BuildValidAudiences(ClientId, ServerUrl);

        audiences.Should().NotContain("https://graph.microsoft.com");
        audiences.Should().NotContain("api://another-api");
        audiences.Should().NotBeEmpty("an empty list would disable audience validation entirely");
    }

    [Fact]
    public void Without_a_client_id_only_the_server_url_is_accepted()
    {
        var audiences = McpAppFactory.BuildValidAudiences(null, ServerUrl);

        audiences.Should().OnlyContain(a => a.StartsWith(ServerUrl.TrimEnd('/')));
    }
}
