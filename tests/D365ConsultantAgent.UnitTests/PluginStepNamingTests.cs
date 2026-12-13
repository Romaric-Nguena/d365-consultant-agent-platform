using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Le nom d'une classe d'étape <b>est</b> son enregistrement.
///
/// <para>Structure retenue avec le donneur d'ordre le 03/08/2026, sur le modèle de son projet de
/// référence : un dossier par table, une classe par message et stade. Le bénéfice n'est pas
/// esthétique — <c>contoso_expense/PostDelete.cs</c> ne peut désigner qu'une chose, donc
/// l'enregistrement se lit dans l'arbre du code au lieu de se découvrir dans une console.</para>
///
/// <para>Et ce bénéfice ne vaut que si <b>rien ne peut le contredire</b> : d'où la table unique
/// figée ici, partagée par le générateur de code et par le refus d'enregistrement.</para>
/// </summary>
public class PluginStepNamingTests
{
    [Theory]
    [InlineData("PreOperation", "Create", "PreCreate")]
    [InlineData("PostOperation", "Create", "PostCreate")]
    [InlineData("PreOperation", "Update", "PreUpdate")]
    [InlineData("PostOperation", "Update", "PostUpdate")]
    [InlineData("PreOperation", "Delete", "PreDelete")]
    [InlineData("PostOperation", "Delete", "PostDelete")]
    public void The_six_step_classes_are_derived_from_message_and_stage(string stage, string message, string attendu)
    {
        PluginStepNaming.ClassNameFor(stage, message).Should().Be(attendu);
    }

    [Fact]
    public void Pre_validation_keeps_its_full_name()
    {
        // L'abréger en « Pre » le confondrait avec PreOperation, alors que c'est un stade distinct :
        // hors transaction, et sans images. Deux choses qui ne se ressemblent pas ne doivent pas
        // porter le même préfixe.
        PluginStepNaming.ClassNameFor("PreValidation", "Update").Should().Be("PreValidationUpdate");
    }

    [Fact]
    public void The_case_of_the_message_does_not_change_the_class_name()
    {
        PluginStepNaming.ClassNameFor("postoperation", "update").Should().Be("PostUpdate");
    }

    [Fact]
    public void A_message_outside_the_convention_has_no_derived_name()
    {
        // Associate, SetState… existent, mais aucune convention ne les couvre : rendre un nom
        // inventé donnerait une classe que la règle d'enregistrement ne saurait pas relire.
        PluginStepNaming.ClassNameFor("PostOperation", "Associate").Should().BeNull();
    }

    [Theory]
    [InlineData("Contoso.Plugins.contoso_expense.PostUpdate", "PostOperation", "Update")]
    [InlineData("PreDelete", "PreOperation", "Delete")]
    [InlineData("A.B.PreValidationCreate", "PreValidation", "Create")]
    public void A_conforming_class_name_says_what_it_is_registered_on(string type, string stage, string message)
    {
        PluginStepNaming.Parse(type).Should().Be((stage, message));
    }

    [Theory]
    [InlineData("ExpenseLineTotalPlugin")]
    [InlineData("Contoso.Plugins.quote.RecalculateVat")]
    [InlineData("")]
    [InlineData(null)]
    public void A_free_class_name_is_not_constrained(string? type)
    {
        // Une TMA reprend des assemblies existantes, aux noms libres. Les refuser rendrait D365ConsultantAgent
        // inutilisable sur du patrimoine — la règle ne mord que sur ce qui suit la convention.
        PluginStepNaming.Parse(type).Should().BeNull();
    }
}
