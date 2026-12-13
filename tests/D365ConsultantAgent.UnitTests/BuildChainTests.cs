using FluentAssertions;
using D365ConsultantAgent.Core;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-001 placeholder tests: prove that the build chain (solution, project
/// references, test runner) is wired correctly. Real domain tests arrive with F-002.
/// </summary>
public class BuildChainTests
{
    [Fact]
    public void Core_assembly_is_referenced_and_loadable()
    {
        var assembly = typeof(AssemblyMarker).Assembly;

        assembly.GetName().Name.Should().Be("D365ConsultantAgent.Core");
    }
}
