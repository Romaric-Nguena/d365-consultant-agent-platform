using D365ConsultantAgent.ControlPlane;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class TenantSchemaNameTests
{
    [Theory]
    [InlineData("tenant_a")]
    [InlineData("client42")]
    [InlineData("a")]
    [InlineData("t_0123456789")]
    public void Valid_schema_names_pass(string name)
    {
        var act = () => TenantSchemaName.Validate(name);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Tenant_A")] // uppercase
    [InlineData("1tenant")] // starts with digit
    [InlineData("tenant-a")] // hyphen
    [InlineData("tenant a")] // space
    [InlineData("tenant\"; DROP SCHEMA public; --")] // injection attempt
    [InlineData("public")] // reserved
    [InlineData("information_schema")] // reserved
    [InlineData("pg_catalog")] // reserved prefix
    public void Invalid_or_reserved_schema_names_are_refused(string name)
    {
        var act = () => TenantSchemaName.Validate(name);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Names_longer_than_63_characters_are_refused()
    {
        var tooLong = "a" + new string('b', 63);

        var act = () => TenantSchemaName.Validate(tooLong);

        act.Should().Throw<ArgumentException>();
    }
}
