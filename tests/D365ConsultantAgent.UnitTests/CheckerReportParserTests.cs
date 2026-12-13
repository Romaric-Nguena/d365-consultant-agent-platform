using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class CheckerReportParserTests
{
    private const string SarifWithIssues = """
        {
          "runs": [
            {
              "results": [
                { "ruleId": "web-use-async", "level": "error", "message": { "text": "Sync XHR detected" }, "properties": { "severity": "High" } },
                { "ruleId": "web-avoid-eval", "level": "warning", "message": { "text": "eval used" }, "properties": { "severity": "Medium" } },
                { "ruleId": "web-avoid-eval", "level": "warning", "message": { "text": "eval used again" }, "properties": { "severity": "Medium" } }
              ]
            }
          ]
        }
        """;

    private const string CleanSarif = """{ "runs": [ { "results": [] } ] }""";

    [Fact]
    public void Parses_counts_and_issues_by_severity()
    {
        var (counts, issues) = CheckerReportParser.Parse(SarifWithIssues);

        counts["High"].Should().Be(1);
        counts["Medium"].Should().Be(2);
        issues.Should().HaveCount(3);
        issues[0].RuleId.Should().Be("web-use-async");
    }

    [Fact]
    public void Critical_or_high_issues_block_the_delivery()
    {
        var (counts, _) = CheckerReportParser.Parse(SarifWithIssues);

        CheckerReportParser.IsBlocking(counts).Should().BeTrue();
    }

    [Fact]
    public void Medium_and_below_do_not_block_by_default()
    {
        var counts = new Dictionary<string, int> { ["Medium"] = 5, ["Low"] = 2, ["Informational"] = 9 };

        CheckerReportParser.IsBlocking(counts).Should().BeFalse();
    }

    [Fact]
    public void Clean_report_passes()
    {
        var (counts, issues) = CheckerReportParser.Parse(CleanSarif);

        counts.Should().BeEmpty();
        issues.Should().BeEmpty();
        CheckerReportParser.IsBlocking(counts).Should().BeFalse();
    }

    [Fact]
    public void Sarif_level_is_used_when_the_checker_severity_is_absent()
    {
        const string sarif = """{ "runs": [ { "results": [ { "ruleId": "x", "level": "error", "message": { "text": "boom" } } ] } ] }""";

        var (counts, _) = CheckerReportParser.Parse(sarif);

        counts["High"].Should().Be(1);
    }
}
