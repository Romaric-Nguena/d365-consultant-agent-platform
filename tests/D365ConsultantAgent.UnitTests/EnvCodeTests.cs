using D365ConsultantAgent.ControlPlane;
using FluentAssertions;
using Xunit;

namespace D365ConsultantAgent.UnitTests;

/// <summary>F-1002 (ADR-015) : le code d'env de l'URL est normalisé — pas d'URL ambiguë.</summary>
public class EnvCodeTests
{
    [Theory]
    [InlineData("Prod Client A", "prod-client-a")]
    [InlineData("  PROD  ", "prod")]
    [InlineData("Récette", "recette")]
    [InlineData("prod__1", "prod-1")]
    [InlineData("env//2", "env-2")]
    [InlineData("Contoso-Prod", "contoso-prod")]
    public void Normalize_produces_a_clean_url_safe_code(string raw, string expected)
    {
        EnvCode.Normalize(raw).Should().Be(expected);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("###")]
    public void Normalize_refuses_an_input_that_yields_nothing(string raw)
    {
        var act = () => EnvCode.Normalize(raw);
        act.Should().Throw<System.ArgumentException>();
    }
}
