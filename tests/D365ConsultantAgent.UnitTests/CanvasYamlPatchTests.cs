using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// ADR-022 : patch cible d'une source d'app canvas (.pa.yaml). Structure conforme au schema
/// pa.schema.yaml v3.0 publie par Microsoft : Screens > Properties / Children, un controle portant
/// Control, Variant, Properties, Children, et toute valeur de propriete etant une formule ^=.*
/// </summary>
public class CanvasYamlPatchTests
{
    private const string Source = """
    Screens:
      Accueil:
        Properties:
          Fill: =RGBA(255, 255, 255, 1)
        Children:
          - Titre:
              Control: Label@2.5.1
              Properties:
                Text: ="Bonjour"
                Size: =24
          - Valider:
              Control: Classic/Button
              Properties:
                Text: ="Envoyer"
                OnSelect: =Notify("Envoye")
    """;

    [Fact]
    public void Le_patch_remplace_UNE_ligne_et_laisse_le_reste_intact()
    {
        // C'est tout l'interet du patch textuel : le diff en pull request doit tenir en une ligne,
        // sans quoi la relecture humaine ne sert a rien.
        var resultat = CanvasYamlPatch.PatchProperty(Source, "Titre", "Text", """="Bonsoir" """.Trim());

        resultat.PreviousFormula.Should().Be("""="Bonjour" """.Trim());

        var avant = Source.Split('\n');
        var apres = resultat.Content.Split('\n');
        apres.Length.Should().Be(avant.Length);
        apres.Where((l, i) => l != avant[i]).Should().ContainSingle("une seule ligne a bouge");
        resultat.Content.Should().Contain("Size: =24").And.Contain("""OnSelect: =Notify("Envoye")""");
    }

    [Fact]
    public void L_indentation_de_la_ligne_patchee_est_preservee()
    {
        var resultat = CanvasYamlPatch.PatchProperty(Source, "Valider", "OnSelect", "=Back()");

        resultat.Content.Split('\n').Should().Contain("            OnSelect: =Back()");
    }

    [Fact]
    public void Une_formule_qui_ne_commence_pas_par_EGAL_est_refusee()
    {
        // Le schema impose ^=.* ; ecrire « Bonjour » casserait l'app au CHARGEMENT, donc loin d'ici.
        var act = () => CanvasYamlPatch.PatchProperty(Source, "Titre", "Text", "Bonjour");

        act.Should().Throw<CanvasYamlException>().WithMessage("*does not start with*").WithMessage("*Power Fx*");
    }

    [Fact]
    public void Une_formule_MULTILIGNE_est_refusee_au_lieu_d_etre_ecrasee()
    {
        var act = () => CanvasYamlPatch.PatchProperty(Source, "Titre", "Text", "=If(true,\n  \"a\", \"b\")");

        act.Should().Throw<CanvasYamlException>().WithMessage("*spans several lines*").WithMessage("*Studio*");
    }

    [Fact]
    public void Un_controle_INCONNU_est_refuse_en_nommant_ceux_qui_existent()
    {
        var act = () => CanvasYamlPatch.PatchProperty(Source, "Annuler", "Text", """="x" """.Trim());

        act.Should().Throw<CanvasYamlException>()
            .WithMessage("*Annuler*").WithMessage("*Titre*").WithMessage("*Valider*");
    }

    [Fact]
    public void Une_propriete_ABSENTE_ne_s_AJOUTE_pas()
    {
        // Dans ce format, une propriete non ecrite est une propriete A SON DEFAUT. L'ajouter serait
        // modifier la structure, pas une valeur.
        var act = () => CanvasYamlPatch.PatchProperty(Source, "Titre", "Visible", "=false");

        act.Should().Throw<CanvasYamlException>()
            .WithMessage("*at its default*").WithMessage("*structure*");
    }

    [Fact]
    public void Un_nom_de_controle_AMBIGU_est_refuse_plutot_que_tranche_au_hasard()
    {
        const string ambigu = """
        Screens:
          A:
            Children:
              - Titre:
                  Control: Label
                  Properties:
                    Text: ="un"
          B:
            Children:
              - Titre:
                  Control: Label
                  Properties:
                    Text: ="deux"
        """;

        var act = () => CanvasYamlPatch.PatchProperty(ambigu, "Titre", "Text", """="x" """.Trim());

        act.Should().Throw<CanvasYamlException>().WithMessage("*2 times*").WithMessage("*wrong control*");
    }

    [Fact]
    public void Un_fichier_portant_un_CODE_COMPONENT_est_refuse_en_entier()
    {
        // Microsoft : editer le .pa.yaml d'une app qui contient un code component « prevent the app
        // from running ». Le cout d'un faux positif est un renvoi vers Studio ; celui d'un faux
        // negatif, une application qui ne demarre plus.
        const string avecPcf = """
        Screens:
          Accueil:
            Children:
              - Carte:
                  Control: contoso_Contoso.MapControl
                  Properties:
                    Zoom: =12
              - Titre:
                  Control: Label
                  Properties:
                    Text: ="Bonjour"
        """;

        var act = () => CanvasYamlPatch.PatchProperty(avecPcf, "Titre", "Text", """="x" """.Trim());

        act.Should().Throw<CanvasYamlException>()
            .WithMessage("*contoso_Contoso.MapControl*").WithMessage("*code component*");
    }

    [Fact]
    public void La_VERSION_d_un_controle_first_party_n_est_pas_prise_pour_un_code_component()
    {
        // « Label@2.5.1 » porte des points dans sa VERSION. Confondre les deux refuserait tout.
        var resultat = CanvasYamlPatch.PatchProperty(Source, "Titre", "Size", "=32");

        resultat.PreviousFormula.Should().Be("=24");
    }

    [Fact]
    public void Les_fins_de_ligne_CRLF_sont_preservees()
    {
        // Sinon un changement d'une ligne produirait un diff de la taille du fichier.
        var crlf = Source.Replace("\n", "\r\n");

        var resultat = CanvasYamlPatch.PatchProperty(crlf, "Titre", "Size", "=32");

        resultat.Content.Should().Contain("\r\n").And.NotContain("\n\n");
    }

    [Fact]
    public void Un_fichier_VIDE_est_refuse()
    {
        var act = () => CanvasYamlPatch.PatchProperty("  ", "Titre", "Text", """="x" """.Trim());

        act.Should().Throw<CanvasYamlException>().WithMessage("*is empty*");
    }
}
