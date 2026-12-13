using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-001 placeholder: proves the integration test project builds and runs.
/// The real integration harness (in-memory MCP server, Testcontainers Postgres)
/// arrives with F-002/F-003.
/// </summary>
public class SmokeTests
{
    [Fact]
    public void Mcp_assembly_is_referenced_and_loadable()
    {
        var assembly = typeof(Program).Assembly;

        assembly.GetName().Name.Should().Be("D365ConsultantAgent.Mcp");
    }
}
