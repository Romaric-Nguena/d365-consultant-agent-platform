using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #146 — un formulaire choisi par défaut doit se dénoncer comme tel.
///
/// <para>Vécu le 25/08/2026. <c>get_form_xml</c> appelé sans <c>formName</c> rend « le premier
/// formulaire principal ». Sur <c>contoso_expense</c>, qui en porte quatre, c'est <i>Manager</i> —
/// et il rend <c>libraries: []</c>. Une session en a conclu que le script du ticket 209 n'était
/// câblé sur aucun formulaire. Il l'était sur <i>User</i>, qui porte la bibliothèque et le handler
/// <c>onload</c>.</para>
///
/// <para>C'est le motif de #118 : une absence rendue comme un fait. Le résultat contenait bien
/// <c>"name": "Manager"</c>, mais comme un champ parmi d'autres — pas comme « vous avez demandé le
/// défaut, en voici un sur quatre ».</para>
/// </summary>
public class FormDefaultSelectionTests
{
    private static DataverseFormInfo Manager(bool parDefaut, params string[] autres) =>
        new(Guid.NewGuid(), "Manager", "contoso_expense", false,
            "<form><tabs><tab name=\"general\" /></tabs></form>", parDefaut, autres);

    [Fact]
    public void Un_formulaire_nomme_explicitement_n_avertit_pas()
    {
        // Rien à dire : le consultant a nommé sa cible, il sait ce qu'il lit.
        var forme = Manager(parDefaut: false, "User", "Information");

        forme.SelectedByDefault.Should().BeFalse();
    }

    [Fact]
    public void Le_defaut_est_signale_avec_ses_voisins()
    {
        var forme = Manager(parDefaut: true, "User", "Information");

        forme.SelectedByDefault.Should().BeTrue();
        forme.OtherMainForms.Should().BeEquivalentTo("User", "Information");
    }

    [Fact]
    public void Sans_voisin_il_n_y_a_rien_a_signaler()
    {
        // Un avertissement permanent n'est plus lu (#118) : quand la table n'a qu'un formulaire
        // principal, le défaut EST le seul choix et le dire n'apporte rien.
        var forme = Manager(parDefaut: true);

        forme.OtherMainForms.Should().BeEmpty();
    }

    [Fact]
    public void Les_valeurs_par_defaut_preservent_les_appelants_existants()
    {
        // Le record est construit à deux endroits hors passerelle (dont un faux de test) : les
        // paramètres optionnels évitent d'imposer une migration pour un champ de confort.
        var forme = new DataverseFormInfo(Guid.NewGuid(), "Information", "contoso_expense", false, "<form />");

        forme.SelectedByDefault.Should().BeFalse();
        forme.OtherMainForms.Should().BeNull();
    }
}
