using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #96 — le fichier livré au client reste-t-il lisible ? Cas réel du 14/08/2026 : 44 lignes, dont
/// une de 6 912 caractères. Compilait, tests verts, PR ouverte, illisible.
/// </summary>
public class SourceFormattingTests
{
    private static string Ligne(int longueur) => new('x', longueur);

    [Fact]
    public void Du_CSharp_normalement_ecrit_ne_declenche_rien()
    {
        var code = "public class Foo\n{\n    public int Bar() => 42;\n}\n";

        SourceFormatting.Inspect("src/Foo.cs", code).Should().BeNull();
    }

    [Fact]
    public void Une_ligne_demesuree_est_reperee_et_situee()
    {
        // Le message doit suffire pour corriger : quel fichier, quelle ligne, quelle longueur.
        var code = $"public class Foo\n{{\n    {Ligne(6912)}\n}}\n";

        var constat = SourceFormatting.Inspect("src/Services/Recalcul.cs", code);

        constat.Should().NotBeNull()
            .And.Contain("src/Services/Recalcul.cs")
            .And.Contain("line 3")
            .And.Contain("6916", "la longueur constatée dit à quel point c'est anormal");
    }

    [Fact]
    public void Le_seuil_laisse_passer_ce_qui_reste_relisable()
    {
        // 500 caractères, c'est déjà très long — mais ce n'est pas l'accident qu'on traque.
        SourceFormatting.Inspect("src/Foo.cs", Ligne(SourceFormatting.MaxLineLength)).Should().BeNull();
        SourceFormatting.Inspect("src/Foo.cs", Ligne(SourceFormatting.MaxLineLength + 1)).Should().NotBeNull();
    }

    [Fact]
    public void Les_fins_de_ligne_Windows_ne_comptent_pas_pour_de_la_longueur()
    {
        SourceFormatting.Inspect("src/Foo.cs", $"{Ligne(SourceFormatting.MaxLineLength)}\r\nsuite\r\n")
            .Should().BeNull();
    }

    [Fact]
    public void Un_fichier_hors_du_code_source_n_est_pas_concerne()
    {
        // Un .md, un .csv, un .resx : la longueur d'une ligne n'y dit rien de la lisibilité.
        SourceFormatting.Inspect("README.md", Ligne(9000)).Should().BeNull();
        SourceFormatting.Inspect("data/export.csv", Ligne(9000)).Should().BeNull();
    }

    [Fact]
    public void Le_CSharp_bloque_et_le_JavaScript_avertit_seulement()
    {
        // C'est tout l'arbitrage : un .js minifié est un usage réel, une classe C# sur une ligne non.
        SourceFormatting.IsBlocking("src/Foo.cs").Should().BeTrue();
        SourceFormatting.IsBlocking("WebResources/Scripts/contoso_compte.js").Should().BeFalse();
        SourceFormatting.IsBlocking("solution.xml").Should().BeFalse();

        SourceFormatting.Inspect("WebResources/Scripts/contoso_compte.js", Ligne(9000))
            .Should().NotBeNull("toléré ne veut pas dire passé sous silence");
    }

    [Fact]
    public void L_extension_se_reconnait_quelle_qu_en_soit_la_casse()
    {
        SourceFormatting.IsBlocking("src/Foo.CS").Should().BeTrue();
        SourceFormatting.Inspect("src/Foo.CS", Ligne(9000)).Should().NotBeNull();
    }
}
