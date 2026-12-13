using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class PlanHashTests
{
    [Fact]
    public void Hash_matches_known_sha256_vector()
    {
        // SHA-256 of the two-character string "{}"
        PlanHash.Compute("{}").Should().Be("44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a");
    }

    [Fact]
    public void Hash_is_64_lowercase_hex_chars()
    {
        var hash = PlanHash.Compute("""{"steps":[{"op":"create_column"}]}""");

        hash.Should().HaveLength(64).And.MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void Any_modification_changes_the_hash()
    {
        var original = PlanHash.Compute("""{"steps":[1,2,3]}""");
        var modified = PlanHash.Compute("""{"steps":[1,2,4]}""");
        var whitespace = PlanHash.Compute("""{"steps":[1,2,3] }""");

        original.Should().NotBe(modified);
        original.Should().NotBe(whitespace, "even whitespace invalidates an approval");
        PlanHash.Compute("""{"steps":[1,2,3]}""").Should().Be(original, "hashing is deterministic");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_plans_are_refused(string plan)
    {
        var act = () => PlanHash.Compute(plan);

        act.Should().Throw<ArgumentException>();
    }
}
