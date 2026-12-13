using D365ConsultantAgent.Knowledge;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #58 — indexer le JavaScript par ses <b>références</b>, pas par sa syntaxe.
///
/// <para>Jusqu'au 30/07/2026, <c>index_code_repos</c> ne lisait que le <c>.cs</c>. Le JavaScript
/// était invisible des trois côtés : jamais poussé au dépôt, absent de l'index, illisible depuis
/// Dataverse. C'est l'un des scénarios de diagnostic du donneur d'ordre — « l'erreur vient-elle du
/// script ? » — et la réponse était : impossible à savoir.</para>
///
/// <para>Ces tests utilisent le script réellement livré en T4b : un cas d'usage, pas un exemple
/// fabriqué pour passer.</para>
/// </summary>
public class JavaScriptReferenceParserTests
{
    private const string ScriptT4b = """
        "use strict";
        var Contoso = window.Contoso || {};
        Contoso.ExpenseReport = (function () {
            function valeur(formContext, nom) {
                var attribut = formContext.getAttribute(nom);
                return attribut ? attribut.getValue() : null;
            }
            function categorieManquante(formContext) {
                return formContext.getAttribute("demo_categorycode").getValue() === null;
            }
            var onSubmit = function (primaryControl) {
                var totalHT = formContext.getAttribute("contoso_reporttotalamount").getValue();
                var taux = formContext.getControl("demo_reportvatratedec");
                Xrm.WebApi.retrieveMultipleRecords("contoso_expense", "?$select=demo_vatratedec");
            };
            return { onSubmit: onSubmit };
        })();
        """;

    [Fact]
    public void The_columns_a_script_touches_are_what_answers_the_diagnostic_question()
    {
        var lu = JavaScriptReferenceParser.Parse(ScriptT4b);

        lu.Columns.Should().Contain("demo_categorycode")
            .And.Contain("contoso_reporttotalamount")
            .And.Contain("demo_reportvatratedec")
            .And.Contain("demo_vatratedec", "une colonne citee dans un $select compte aussi");
    }

    [Fact]
    public void A_table_queried_through_the_web_api_is_recognised_as_a_table()
    {
        var lu = JavaScriptReferenceParser.Parse(ScriptT4b);

        lu.Tables.Should().ContainSingle().Which.Should().Be("contoso_expense");
        lu.Columns.Should().NotContain("contoso_expense", "une table n'est pas une colonne");
    }

    [Fact]
    public void The_three_ways_of_writing_a_function_are_all_seen()
    {
        var lu = JavaScriptReferenceParser.Parse(ScriptT4b);

        lu.Functions.Should().Contain("valeur")
            .And.Contain("categorieManquante", "declaration classique")
            .And.Contain("onSubmit", "affectation a une variable");
    }

    [Fact]
    public void A_column_named_twice_is_listed_once()
    {
        var lu = JavaScriptReferenceParser.Parse(
            """getAttribute("demo_categorycode"); // demo_categorycode est obligatoire""");

        lu.Columns.Should().ContainSingle(c => c == "demo_categorycode",
            "lue par un accesseur ET citee en commentaire, elle reste une seule reference");
    }

    [Fact]
    public void An_empty_or_blank_file_yields_nothing_rather_than_throwing()
    {
        // Un depot client contient des fichiers vides, generes ou minifies. Aucun ne doit faire
        // tomber une indexation qui parcourt des centaines de fichiers.
        JavaScriptReferenceParser.Parse("   ").Columns.Should().BeEmpty();
        JavaScriptReferenceParser.Parse(string.Empty).Functions.Should().BeEmpty();
    }
}
