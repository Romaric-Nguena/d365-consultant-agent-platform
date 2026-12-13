using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #150 — le scanner de motifs interdits ne lit plus les commentaires.
///
/// <para>Le 25/08/2026, <c>upsert_webresource</c> a refusé un script du ticket 205 sur
/// <c>window.top</c> ligne 13. Cette ligne était le commentaire que <c>scaffold_webresource</c>
/// venait d'écrire, précisément pour <b>mettre en garde</b> contre <c>window.top</c> : le produit
/// refusait le conseil qu'il donnait lui-même, et aucun accès au DOM n'existait dans le code. Tout
/// consultant qui génère un script de ruban et le déploie sans le modifier percute ce refus au
/// premier essai.</para>
///
/// <para>Le correctif porte sur le scanner et non sur le gabarit : reformuler le commentaire
/// n'aurait fait que déplacer le problème, puisque le premier réflexe d'un développeur est d'écrire
/// « ne pas faire ceci » à côté du code. Les tests ci-dessous vérifient donc les deux directions —
/// le commentaire ne déclenche plus, le code déclenche toujours.</para>
/// </summary>
public class WebResourceLintCommentsTests
{
    /// <summary>Le commentaire exact qui a causé le refus du 25/08, tel que le gabarit l'écrit.</summary>
    private const string CommentaireDuGabarit =
        "// DO NOT DO THIS HERE: hide a button by touching the DOM (window.top, querySelector, MutationObserver).";

    [Fact]
    public void Le_commentaire_du_gabarit_ne_declenche_plus()
    {
        var script = $"var CONTOSO = CONTOSO || {{}};\n{CommentaireDuGabarit}\nCONTOSO.f = function () {{ }};\n";

        WebResourceLint.Analyze(script).Should().BeEmpty();
    }

    [Theory]
    [InlineData("// window.top is unsupported")]
    [InlineData("/* window.top is unsupported */")]
    [InlineData("/*\n * document.getElementById is unsupported\n */")]
    [InlineData("var x = 1; // querySelector here would be wrong")]
    public void Aucun_motif_n_est_releve_dans_un_commentaire(string commentaire)
    {
        WebResourceLint.Analyze(commentaire + "\nvar ok = 1;\n").Should().BeEmpty();
    }

    [Theory]
    [InlineData("var w = window.top;", "window.top")]
    [InlineData("var e = document.getElementById('x');", "document. (DOM access)")]
    [InlineData("alert('hello');", "alert(")]
    [InlineData("var a = Xrm.Page.getAttribute('x');", "Xrm.Page")]
    public void Le_code_reel_declenche_toujours(string ligne, string regleAttendue)
    {
        var violations = WebResourceLint.Analyze(ligne);

        violations.Should().Contain(v => v.Rule == regleAttendue);
    }

    [Fact]
    public void Le_numero_de_ligne_reste_celui_du_fichier_d_origine()
    {
        // Trois lignes de commentaire devant : sans conservation des sauts de ligne, la violation
        // serait annoncée ligne 1 et le consultant chercherait au mauvais endroit.
        var script = "// ligne 1\n// ligne 2\n// ligne 3\nvar w = window.top;\n";

        var violations = WebResourceLint.Analyze(script);

        violations.Should().ContainSingle();
        violations[0].Line.Should().Be(4);
    }

    [Fact]
    public void Un_slash_dans_une_chaine_n_ouvre_pas_un_commentaire()
    {
        // Sans le suivi des littéraux, tout ce qui suit "http://" serait effacé — et la violation
        // qui suit passerait inaperçue. Un faux négatif est pire qu'un faux positif ici.
        var script = "var url = \"http://example.com\";\nvar w = window.top;\n";

        var violations = WebResourceLint.Analyze(script);

        violations.Should().ContainSingle();
        violations[0].Line.Should().Be(2);
    }

    [Fact]
    public void Un_motif_dans_une_chaine_reste_releve()
    {
        // On ne neutralise QUE les commentaires. Une chaîne reste du code : elle peut être évaluée,
        // concaténée, injectée — donc elle continue de compter.
        WebResourceLint.Analyze("var s = \"window.top\";").Should().ContainSingle();
    }

    // -------------------------------------------------------------------------------------
    // #159 — la regle `alert(` vise le GLOBAL, pas une methode qui porte ce nom.
    //
    // Vecu le 26/08/2026 sur le ticket 211 : neuf faux positifs d'un coup, tous sur `self.alert(`,
    // un helper prive dont le corps entier etait `Xrm.Navigation.openAlertDialog({ text: message })`
    // — l'API que la regle recommande. Le consultant a du renommer son helper en `notify` pour
    // contenter notre scanner, sans rien changer au comportement.
    // -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("self.alert(message);")]
    [InlineData("this.alert(message);")]
    [InlineData("CONTOSO.Ribbon.alert(message);")]
    [InlineData("obj$.alert(x);")]
    public void Une_methode_nommee_alert_n_est_pas_le_alert_global(string ligne)
    {
        WebResourceLint.Analyze(ligne).Should().BeEmpty();
    }

    [Theory]
    [InlineData("alert('hello');")]
    [InlineData("  alert(x);")]
    [InlineData("if (x) alert(y);")]
    public void Le_alert_global_declenche_toujours(string ligne)
    {
        WebResourceLint.Analyze(ligne).Should().ContainSingle().Which.Rule.Should().Be("alert(");
    }

    [Fact]
    public void L_API_recommandee_n_a_jamais_declenche()
    {
        // La regle est sensible a la casse, donc `openAlertDialog(` passait deja. On le fige :
        // recommander une API que le scanner refuserait serait absurde.
        WebResourceLint.Analyze("Xrm.Navigation.openAlertDialog({ text: message });").Should().BeEmpty();
    }

    [Fact]
    public void Le_helper_reel_du_ticket_211_ne_declenche_plus()
    {
        var script = string.Join('\n',
            "CONTOSO.Ribbon = {",
            "    alert: function (message) {",
            "        return Xrm.Navigation.openAlertDialog({ text: message });",
            "    },",
            "    onSubmit: function (primaryControl) {",
            "        var self = CONTOSO.Ribbon;",
            "        self.alert(\"This report carries no expense line.\");",
            "    }",
            "};");

        WebResourceLint.Analyze(script).Should().BeEmpty();
    }

    [Fact]
    public void Une_apostrophe_echappee_ne_termine_pas_la_chaine()
    {
        var script = "var s = 'it\\'s fine';\nvar w = window.top;\n";

        var violations = WebResourceLint.Analyze(script);

        violations.Should().ContainSingle();
        violations[0].Line.Should().Be(2);
    }
}
