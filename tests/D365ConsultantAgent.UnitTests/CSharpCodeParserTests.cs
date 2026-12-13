using D365ConsultantAgent.Knowledge;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class CSharpCodeParserTests
{
    private const string PluginSource = """
        using Microsoft.Xrm.Sdk;
        using Microsoft.Xrm.Sdk.Query;

        namespace Acme.Plugins.Quotes
        {
            public class QuotePostUpdatePlugin : IPlugin
            {
                public void Execute(IServiceProvider serviceProvider)
                {
                    if (context.MessageName != "Update" || context.PrimaryEntityName != "quote")
                        return;

                    var query = new QueryExpression("quotedetail");
                    service.Delete("quotedetail", detail.Id);
                }

                private void RecalculateTotals(IOrganizationService service)
                {
                }
            }
        }
        """;

    private const string HelperSource = """
        namespace Acme.Plugins.Helpers
        {
            public static class MoneyHelper
            {
                public static decimal Round(decimal value) => value;
            }
        }
        """;

    [Fact]
    public void Plugin_class_is_parsed_with_entities_messages_and_methods()
    {
        var classes = CSharpCodeParser.Parse(PluginSource);

        var plugin = classes.Should().ContainSingle().Subject;
        plugin.ClassName.Should().Be("QuotePostUpdatePlugin");
        plugin.Namespace.Should().Be("Acme.Plugins.Quotes");
        plugin.IsPlugin.Should().BeTrue();
        plugin.Entities.Should().Contain(["quote", "quotedetail"]);
        plugin.Messages.Should().Contain("Update");
        plugin.Methods.Should().Contain(["Execute", "RecalculateTotals"]);
        plugin.Excerpt.Should().Contain("class QuotePostUpdatePlugin");
    }

    [Fact]
    public void Non_plugin_class_is_indexed_without_the_plugin_flag()
    {
        var classes = CSharpCodeParser.Parse(HelperSource);

        var helper = classes.Should().ContainSingle().Subject;
        helper.ClassName.Should().Be("MoneyHelper");
        helper.IsPlugin.Should().BeFalse();
        helper.Entities.Should().BeEmpty();
    }

    [Fact]
    public void Message_is_inferred_from_the_class_name_when_not_in_code()
    {
        const string source = """
            namespace X
            {
                public class AccountPreCreatePlugin : IPlugin
                {
                    public void Execute(IServiceProvider sp) { }
                }
            }
            """;

        var parsed = CSharpCodeParser.Parse(source).Single();

        parsed.Messages.Should().Contain("Create");
        parsed.IsPlugin.Should().BeTrue();
    }
}
