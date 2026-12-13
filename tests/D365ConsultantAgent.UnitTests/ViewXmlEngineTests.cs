using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class ViewXmlEngineTests
{
    private static readonly DataverseTableInfo Table = new(
        "cts_invoice", 10021, "cts_invoiceid", ["cts_invoiceid", "cts_name", "cts_delay", "cts_status", "createdon"]);

    [Fact]
    public void Built_fetchxml_is_valid_and_lists_the_columns()
    {
        var fetchXml = ViewXmlEngine.BuildFetchXml("cts_invoice", ["cts_name", "cts_delay"]);

        var attributes = ViewXmlEngine.ValidateFetchXml(fetchXml, Table);

        attributes.Should().ContainInOrder("cts_name", "cts_delay");
    }

    [Fact]
    public void Valid_custom_fetchxml_with_filters_and_orders_passes()
    {
        const string fetchXml = """
            <fetch>
              <entity name="cts_invoice">
                <attribute name="cts_name"/>
                <attribute name="cts_delay"/>
                <filter><condition attribute="cts_status" operator="eq" value="1"/></filter>
                <order attribute="createdon" descending="true"/>
              </entity>
            </fetch>
            """;

        var attributes = ViewXmlEngine.ValidateFetchXml(fetchXml, Table);

        attributes.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("<fetch><entity name='cts_invoice'><attribute name='cts_name'", "malformed")]
    [InlineData("<query><entity name='cts_invoice'/></query>", "root element must be <fetch>")]
    [InlineData("<fetch></fetch>", "exactly one <entity>")]
    [InlineData("<fetch><entity name='account'><attribute name='name'/></entity></fetch>", "belongs to 'cts_invoice'")]
    [InlineData("<fetch><entity name='cts_invoice'><all-attributes/></entity></fetch>", "explicitly")]
    [InlineData("<fetch><entity name='cts_invoice'></entity></fetch>", "no column")]
    [InlineData("<fetch><entity name='cts_invoice'><attribute name='cts_ghost'/></entity></fetch>", "does not exist")]
    [InlineData("<fetch><entity name='cts_invoice'><attribute name='cts_name'/><order attribute='cts_ghost'/></entity></fetch>", "does not exist")]
    public void Invalid_fetchxml_is_refused_with_an_actionable_message(string fetchXml, string expectedFragment)
    {
        var act = () => ViewXmlEngine.ValidateFetchXml(fetchXml, Table);

        act.Should().Throw<FetchXmlValidationException>().WithMessage($"*{expectedFragment}*");
    }

    [Fact]
    public void Dtd_payloads_are_rejected()
    {
        const string fetchXml = """<?xml version="1.0"?><!DOCTYPE fetch [<!ENTITY x "y">]><fetch><entity name="cts_invoice"><attribute name="cts_name"/></entity></fetch>""";

        var act = () => ViewXmlEngine.ValidateFetchXml(fetchXml, Table);

        act.Should().Throw<FetchXmlValidationException>();
    }

    [Fact]
    public void Layout_is_built_server_side_with_the_table_identity()
    {
        var layout = ViewXmlEngine.BuildLayoutXml(Table, ["cts_name", "cts_delay"]);

        layout.Should().Contain("object=\"10021\"")
            .And.Contain("id=\"cts_invoiceid\"")
            .And.Contain("name=\"cts_name\"")
            .And.Contain("name=\"cts_delay\"");
    }

    [Fact]
    public void Layout_refuses_unknown_columns()
    {
        var act = () => ViewXmlEngine.BuildLayoutXml(Table, ["cts_ghost"]);

        act.Should().Throw<FetchXmlValidationException>().WithMessage("*cts_ghost*");
    }
}
