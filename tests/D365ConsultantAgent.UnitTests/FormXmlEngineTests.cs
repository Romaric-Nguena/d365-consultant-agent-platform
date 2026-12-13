using System.Xml.Linq;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-501: the semantic operations of the FormXML engine. The fixture mirrors the official
/// schema hierarchy (form > tabs > tab > columns > column > sections > section > rows > row >
/// cell > control) so structural regressions surface here, not on a real environment.
/// </summary>
public class FormXmlEngineTests
{
    private const string Fixture = """
        <form><tabs>
          <tab name="general" id="{11111111-1111-1111-1111-111111111111}" visible="true">
            <labels><label description="General" languagecode="1033" /></labels>
            <columns><column width="100%"><sections>
              <section name="summary" id="{22222222-2222-2222-2222-222222222222}" showlabel="true" visible="true" columns="1">
                <labels><label description="Summary" languagecode="1033" /></labels>
                <rows><row><cell id="{33333333-3333-3333-3333-333333333333}" showlabel="true">
                  <labels><label description="Name" languagecode="1033" /></labels>
                  <control id="cts_name" classid="{270BD3DB-D9AF-4782-9025-509E298DEC0A}" datafieldname="cts_name" disabled="false" />
                </cell></row></rows>
              </section>
            </sections></column></columns>
          </tab>
          <tab name="details" id="{44444444-4444-4444-4444-444444444444}" visible="true">
            <columns><column width="100%"><sections>
              <section name="misc" id="{55555555-5555-5555-5555-555555555555}" showlabel="true" visible="true" columns="1">
                <rows />
              </section>
            </sections></column></columns>
          </tab>
        </tabs></form>
        """;

    private static XDocument Patched(string xml) => XDocument.Parse(xml);

    [Fact]
    public void Add_field_places_a_bound_control_in_the_section()
    {
        var result = FormXmlEngine.Apply(Fixture, new AddFieldOperation("cts_delayint", "summary", "Delai"));

        var control = Patched(result).Descendants("control")
            .Should().ContainSingle(c => (string?)c.Attribute("datafieldname") == "cts_delayint").Subject;
        control.Attribute("classid")!.Value.Should().Be(FormXmlEngine.StandardFieldClassId);
        control.Parent!.Name.LocalName.Should().Be("cell");
        control.Ancestors("section").Single().Attribute("name")!.Value.Should().Be("summary");
        control.Parent.Descendants("label").Single().Attribute("description")!.Value.Should().Be("Delai");

        // Targeted edit: the pre-existing control is untouched.
        FormXmlEngine.BoundColumns(result).Should().Contain(["cts_name", "cts_delayint"]);
    }

    [Fact]
    public void Add_field_refuses_a_column_already_on_the_form_and_an_unknown_section()
    {
        var duplicate = () => FormXmlEngine.Apply(Fixture, new AddFieldOperation("cts_name", "summary"));
        duplicate.Should().Throw<FormPatchException>().WithMessage("*already on the form*");

        var ghostSection = () => FormXmlEngine.Apply(Fixture, new AddFieldOperation("cts_delayint", "ghost"));
        ghostSection.Should().Throw<FormPatchException>().WithMessage("*does not exist*summary, misc*",
            "the refusal lists the sections the consultant can actually target");
    }

    [Fact]
    public void Add_tab_creates_the_minimal_valid_skeleton()
    {
        var result = FormXmlEngine.Apply(Fixture, new AddTabOperation("relance", "Relance", "delais", "Délais"));

        var tab = Patched(result).Descendants("tab")
            .Should().ContainSingle(t => (string?)t.Attribute("name") == "relance").Subject;
        tab.Attribute("id").Should().NotBeNull("the platform needs a form guid");
        tab.Element("columns")!.Element("column")!.Element("sections")!.Element("section")!
            .Attribute("name")!.Value.Should().Be("delais", "schema: a tab needs column > sections > section");
        tab.Descendants("rows").Should().ContainSingle("the section is ready to receive fields");

        var duplicate = () => FormXmlEngine.Apply(result, new AddTabOperation("relance"));
        duplicate.Should().Throw<FormPatchException>().WithMessage("*already exists*");
    }

    [Fact]
    public void Move_section_relocates_it_under_the_target_tab()
    {
        var result = FormXmlEngine.Apply(Fixture, new MoveSectionOperation("summary", "details"));

        var document = Patched(result);
        var moved = document.Descendants("section").Single(s => (string?)s.Attribute("name") == "summary");
        moved.Ancestors("tab").Single().Attribute("name")!.Value.Should().Be("details");
        moved.Descendants("control").Should().ContainSingle("the section keeps its content");
        document.Descendants("tab").Single(t => (string?)t.Attribute("name") == "general")
            .Descendants("section").Should().BeEmpty();

        var ghostTab = () => FormXmlEngine.Apply(Fixture, new MoveSectionOperation("summary", "ghost"));
        ghostTab.Should().Throw<FormPatchException>().WithMessage("*Tab 'ghost' does not exist*");
    }

    [Theory]
    [InlineData("tab", "general")]
    [InlineData("section", "summary")]
    [InlineData("field", "cts_name")]
    public void Set_visibility_toggles_the_target(string targetType, string target)
    {
        var hidden = FormXmlEngine.Apply(Fixture, new SetVisibilityOperation(targetType, target, false));

        var document = Patched(hidden);
        var element = targetType switch
        {
            "tab" => document.Descendants("tab").Single(t => (string?)t.Attribute("name") == target),
            "section" => document.Descendants("section").Single(s => (string?)s.Attribute("name") == target),
            _ => document.Descendants("control").Single(c => (string?)c.Attribute("datafieldname") == target).Parent!,
        };
        element.Attribute("visible")!.Value.Should().Be("false");

        FormXmlEngine.Apply(hidden, new SetVisibilityOperation(targetType, target, true))
            .Should().Contain("visible=\"true\"");
    }

    [Fact]
    public void Set_visibility_refuses_unknown_targets_and_types()
    {
        var ghost = () => FormXmlEngine.Apply(Fixture, new SetVisibilityOperation("tab", "ghost", false));
        ghost.Should().Throw<FormPatchException>();

        var badType = () => FormXmlEngine.Apply(Fixture, new SetVisibilityOperation("button", "x", false));
        badType.Should().Throw<FormPatchException>().WithMessage("*tab, section, field*");
    }

    [Fact]
    public void Library_and_event_handler_are_attached_per_the_schema()
    {
        var withLibrary = FormXmlEngine.Apply(Fixture, new AddFormLibraryOperation("cts_/js/invoice_form.js"));
        var library = Patched(withLibrary).Descendants("Library").Should().ContainSingle().Subject;
        library.Attribute("name")!.Value.Should().Be("cts_/js/invoice_form.js");
        library.Attribute("libraryUniqueId").Should().NotBeNull("required by the schema");

        var withHandler = FormXmlEngine.Apply(withLibrary,
            new BindFormEventOperation("onload", "cts_/js/invoice_form.js", "Invoice.onLoad"));
        var handler = Patched(withHandler).Descendants("Handler").Should().ContainSingle().Subject;
        handler.Attribute("functionName")!.Value.Should().Be("Invoice.onLoad");
        handler.Attribute("libraryName")!.Value.Should().Be("cts_/js/invoice_form.js");
        handler.Attribute("handlerUniqueId").Should().NotBeNull("required by the schema");
        handler.Attribute("passExecutionContext")!.Value.Should().Be("true");
        handler.Ancestors("event").Single().Attribute("name")!.Value.Should().Be("onload");

        // Idempotent: re-applying both operations changes nothing.
        var again = FormXmlEngine.Apply(
            FormXmlEngine.Apply(withHandler, new AddFormLibraryOperation("cts_/js/invoice_form.js")),
            new BindFormEventOperation("onload", "cts_/js/invoice_form.js", "Invoice.onLoad"));
        Patched(again).Descendants("Handler").Should().ContainSingle();
        Patched(again).Descendants("Library").Should().ContainSingle();
    }

    [Fact]
    public void Un_onchange_DECLARE_DANS_LE_FORMULAIRE_est_refuse_et_le_refus_enseigne()
    {
        // #127, arbitrage du 21/08/2026 sur constat du donneur d'ordre. Un onchange déclaré dans le
        // concepteur s'écrit `<event name="onchange" attribute="...">` : le gestionnaire est attaché
        // AU CONTRÔLE de la colonne. Le formulaire gagne une dépendance sur elle, retirer le champ
        // de l'onglet emporte le gestionnaire sans un mot, et chaque colonne à écouter en plus coûte
        // un patch de formulaire — donc une approbation, pour du câblage.
        var withLibrary = FormXmlEngine.Apply(Fixture, new AddFormLibraryOperation("cts_/js/invoice_form.js"));

        // Le nom de la colonne reste exigé d'abord : sans lui, on ne saurait même pas quoi conseiller.
        var missingAttribute = () => FormXmlEngine.Apply(withLibrary,
            new BindFormEventOperation("onchange", "cts_/js/invoice_form.js", "Invoice.onDelayChange"));
        missingAttribute.Should().Throw<FormPatchException>().WithMessage("*column it watches*");

        var refuse = () => FormXmlEngine.Apply(withLibrary,
            new BindFormEventOperation("onchange", "cts_/js/invoice_form.js", "Invoice.onDelayChange", "cts_delayint"));

        // Le refus doit nommer le motif à écrire, pas seulement interdire : un agent à qui on dit
        // « non » sans montrer le remplacement essaiera autre chose de pire.
        refuse.Should().Throw<FormPatchException>()
            .WithMessage("*addOnChange*")
            .Which.Message.Should().Contain("cts_delayint", "le conseil doit être copiable tel quel")
                .And.Contain("onload")
                .And.Contain("allowFormBoundOnChange", "l'échappatoire doit être nommée");
    }

    [Fact]
    public void L_echappatoire_reste_ouverte_et_produit_le_meme_XML_qu_avant()
    {
        // Le refus est un garde-fou, pas un mur : un formulaire qui a vraiment besoin de la liaison
        // déclarée doit rester servi — la décision devient seulement explicite.
        var withLibrary = FormXmlEngine.Apply(Fixture, new AddFormLibraryOperation("cts_/js/invoice_form.js"));

        var result = FormXmlEngine.Apply(withLibrary, new BindFormEventOperation(
            "onchange", "cts_/js/invoice_form.js", "Invoice.onDelayChange", "cts_delayint",
            AllowFormBoundOnChange: true));

        var element = Patched(result).Descendants("event").Single();
        element.Attribute("attribute")!.Value.Should().Be("cts_delayint");
        element.Attribute("eventType")!.Value.Should().Be("DataEvent");
    }

    [Fact]
    public void Le_onload_lui_n_est_jamais_refuse_puisque_c_est_le_motif_recommande()
    {
        var withLibrary = FormXmlEngine.Apply(Fixture, new AddFormLibraryOperation("cts_/js/invoice_form.js"));

        var result = FormXmlEngine.Apply(withLibrary,
            new BindFormEventOperation("onload", "cts_/js/invoice_form.js", "Invoice.onLoad"));

        var element = Patched(result).Descendants("event").Single();
        element.Attribute("name")!.Value.Should().Be("onload");
        element.Attribute("attribute").Should().BeNull("un onload ne surveille aucune colonne");
    }

    [Fact]
    public void A_handler_without_its_library_is_refused()
    {
        var act = () => FormXmlEngine.Apply(Fixture,
            new BindFormEventOperation("onload", "cts_/js/ghost.js", "Ghost.onLoad"));

        act.Should().Throw<FormPatchException>().WithMessage("*not attached to the form*add_form_library*");
    }

    [Fact]
    public void Unsupported_event_and_malformed_xml_are_refused()
    {
        var withLibrary = FormXmlEngine.Apply(Fixture, new AddFormLibraryOperation("cts_/js/f.js"));
        var badEvent = () => FormXmlEngine.Apply(withLibrary, new BindFormEventOperation("ondelete", "cts_/js/f.js", "F.x"));
        badEvent.Should().Throw<FormPatchException>().WithMessage("*onload, onsave, onchange*");

        var malformed = () => FormXmlEngine.Apply("<form><tabs>", new AddFieldOperation("c", "s"));
        malformed.Should().Throw<FormPatchException>().WithMessage("*not well formed*");

        var empty = () => FormXmlEngine.Apply("  ", new AddFieldOperation("c", "s"));
        empty.Should().Throw<FormPatchException>().WithMessage("*empty*");
    }
}
