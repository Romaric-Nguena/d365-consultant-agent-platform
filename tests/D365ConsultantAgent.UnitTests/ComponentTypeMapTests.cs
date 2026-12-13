using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class ComponentTypeMapTests
{
    [Theory]
    [InlineData("table", 1)]
    [InlineData("column", 2)]
    [InlineData("optionset", 9)]
    [InlineData("relationship", 10)]
    [InlineData("view", 26)]
    [InlineData("form", 60)]
    [InlineData("webresource", 61)]
    [InlineData("Table", 1)] // case-insensitive
    public void Supported_semantic_names_map_to_dataverse_codes(string name, int expected)
    {
        ComponentTypeMap.ToCode(name).Should().Be(expected);
    }

    [Theory]
    [InlineData("entity")] // use 'table'
    [InlineData("plugin")] // not in the MVP write scope
    [InlineData("")]
    public void Unsupported_types_are_refused_with_the_supported_list(string name)
    {
        var act = () => ComponentTypeMap.ToCode(name);

        act.Should().Throw<ArgumentException>().WithMessage("*table, column*");
    }

    [Fact]
    public void Codes_map_back_to_readable_names_with_fallback()
    {
        ComponentTypeMap.ToName(1).Should().Be("table");
        ComponentTypeMap.ToName(92).Should().Be("pluginstep");
        ComponentTypeMap.ToName(424242).Should().Be("type_424242");
    }
}
