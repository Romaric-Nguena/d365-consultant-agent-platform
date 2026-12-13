using System.Xml.Linq;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// L10a — le plan de site. C'est ici que l'invariant I1 se tient sur les applications : le modèle
/// décrit des zones, des groupes et des sous-zones ; le serveur produit le XML et refuse ce qui ne
/// tient pas.
///
/// <para>Schéma officiel vérifié sur Learn le 16/08/2026 : <c>Id</c> obligatoire et restreint à
/// <c>[a-zA-Z0-9_]</c>, attribut <c>Title</c> déprécié au profit de <c>Titles/Title</c> + LCID.</para>
/// </summary>
public class SiteMapBuilderTests
{
    private static IReadOnlyList<SiteMapArea> UnPlanSimple() =>
    [
        new SiteMapArea("Suivi des dossiers",
        [
            new SiteMapGroup("Dossiers",
            [
                new SiteMapSubArea("Tous les dossiers", Entity: "contoso_dossier"),
            ]),
        ]),
    ];

    private static XDocument Construire(IReadOnlyList<SiteMapArea> zones) =>
        XDocument.Parse(SiteMapBuilder.Build(zones));

    [Fact]
    public void Un_titre_metier_devient_un_identifiant_VALIDE()
    {
        // « Suivi des dossiers » n'est pas un Id acceptable : espaces interdits par le schéma.
        var zone = Construire(UnPlanSimple()).Root!.Element("Area")!;

        zone.Attribute("Id")!.Value.Should().Be("Suivi_des_dossiers");
        zone.Attribute("Id")!.Value.Should().MatchRegex("^[a-zA-Z0-9_]+$");
    }

    [Fact]
    public void Le_titre_passe_par_l_element_Titles_et_non_par_l_attribut_deprecie()
    {
        var zone = Construire(UnPlanSimple()).Root!.Element("Area")!;

        zone.Attribute("Title").Should().BeNull("l'attribut Title est deprecie par le schema officiel");
        var titre = zone.Element("Titles")!.Element("Title")!;
        titre.Attribute("Title")!.Value.Should().Be("Suivi des dossiers");
        titre.Attribute("LCID")!.Value.Should().Be("1036", "le LCID est obligatoire, il n'a pas de defaut implicite");
    }

    [Fact]
    public void Une_sous_zone_sur_une_table_porte_son_nom_LOGIQUE_en_minuscules()
    {
        var zones = new[]
        {
            new SiteMapArea("Zone", [new SiteMapGroup("Groupe", [new SiteMapSubArea("Dossiers", Entity: "Contoso_Dossier")])]),
        };

        Construire(zones).Descendants("SubArea").Single()
            .Attribute("Entity")!.Value.Should().Be("contoso_dossier");
    }

    [Fact]
    public void Les_accents_disparaissent_des_identifiants_mais_PAS_des_titres()
    {
        var zones = new[]
        {
            new SiteMapArea("Réclamations", [new SiteMapGroup("Suivi", [new SiteMapSubArea("À traiter", Entity: "contoso_reclamation")])]),
        };

        var zone = Construire(zones).Root!.Element("Area")!;
        zone.Attribute("Id")!.Value.Should().Be("Reclamations");
        zone.Element("Titles")!.Element("Title")!.Attribute("Title")!.Value.Should().Be("Réclamations",
            "le titre est ce que le métier lit : il garde ses accents");
    }

    [Fact]
    public void Deux_titres_identiques_au_MEME_niveau_recoivent_des_identifiants_distincts()
    {
        // Le schéma impose l'unicité des Id ; deux groupes homonymes restent légitimes.
        var zones = new[]
        {
            new SiteMapArea("Zone",
            [
                new SiteMapGroup("Suivi", [new SiteMapSubArea("A", Entity: "contoso_a")]),
                new SiteMapGroup("Suivi", [new SiteMapSubArea("B", Entity: "contoso_b")]),
            ]),
        };

        var ids = Construire(zones).Descendants("Group").Select(g => g.Attribute("Id")!.Value).ToList();
        ids.Should().Equal("Suivi", "Suivi_2");
    }

    [Fact]
    public void Un_meme_identifiant_de_groupe_dans_DEUX_zones_reste_permis()
    {
        // L'unicité imposée par le schéma est celle des Group DANS une Area, pas globale.
        var zones = new[]
        {
            new SiteMapArea("Ventes", [new SiteMapGroup("Suivi", [new SiteMapSubArea("A", Entity: "contoso_a")])]),
            new SiteMapArea("Achats", [new SiteMapGroup("Suivi", [new SiteMapSubArea("B", Entity: "contoso_b")])]),
        };

        Construire(zones).Descendants("Group").Select(g => g.Attribute("Id")!.Value)
            .Should().Equal("Suivi", "Suivi");
    }

    [Fact]
    public void Une_sous_zone_qui_ne_pointe_sur_RIEN_est_refusee()
    {
        var zones = new[] { new SiteMapArea("Zone", [new SiteMapGroup("Groupe", [new SiteMapSubArea("Vide")])]) };

        var act = () => SiteMapBuilder.Build(zones);

        act.Should().Throw<SiteMapException>().WithMessage("*points at nothing*");
    }

    [Fact]
    public void Une_sous_zone_qui_pointe_sur_DEUX_choses_est_refusee()
    {
        // Le schéma tolère les deux, la plateforme en ignore un — et lequel ne se devine pas.
        var zones = new[]
        {
            new SiteMapArea("Zone", [new SiteMapGroup("Groupe",
                [new SiteMapSubArea("Ambigu", Entity: "contoso_a", Url: "https://exemple")])]),
        };

        var act = () => SiteMapBuilder.Build(zones);

        act.Should().Throw<SiteMapException>().WithMessage("*Choose one*");
    }

    [Fact]
    public void Un_plan_vide_ou_une_zone_sans_groupe_sont_refuses()
    {
        var actVide = () => SiteMapBuilder.Build([]);
        actVide.Should().Throw<SiteMapException>().WithMessage("*navigates nowhere*");

        var actSansGroupe = () => SiteMapBuilder.Build([new SiteMapArea("Zone", [])]);
        actSansGroupe.Should().Throw<SiteMapException>().WithMessage("*has no group*");
    }

    [Fact]
    public void Un_identifiant_FOURNI_mais_invalide_est_refuse_en_disant_la_regle()
    {
        var zones = new[]
        {
            new SiteMapArea("Zone", [new SiteMapGroup("Groupe",
                [new SiteMapSubArea("Dossiers", Entity: "contoso_a", Id: "mes dossiers")])]),
        };

        var act = () => SiteMapBuilder.Build(zones);

        act.Should().Throw<SiteMapException>()
            .WithMessage("*letters*").WithMessage("*no space*");
    }

    [Fact]
    public void Un_identifiant_derive_ne_commence_jamais_par_un_chiffre()
    {
        var zones = new[]
        {
            new SiteMapArea("2026", [new SiteMapGroup("Groupe", [new SiteMapSubArea("A", Entity: "contoso_a")])]),
        };

        Construire(zones).Root!.Element("Area")!.Attribute("Id")!.Value.Should().Be("n2026");
    }

    [Fact]
    public void Le_XML_produit_est_bien_forme_et_hierarchise()
    {
        var document = Construire(UnPlanSimple());

        document.Root!.Name.LocalName.Should().Be("SiteMap");
        document.Root.Element("Area")!.Element("Group")!.Element("SubArea").Should().NotBeNull();
    }

    // ---- #124 : relire un plan de site, pour cesser d'écrire à l'aveugle ----

    [Fact]
    public void Un_plan_construit_puis_relu_rend_la_meme_navigation()
    {
        // L'aller-retour est ce qui rend une opération ADDITIVE possible : lire, insérer, réécrire.
        // S'il perd quoi que ce soit, ajouter une entrée détruirait le reste — exactement le risque
        // que l'agent a refusé de prendre le 21/08 en déroulant le ticket 204.
        var xml = SiteMapBuilder.Build(UnPlanSimple());
        var relu = SiteMapBuilder.Parse(xml);

        // Les Id sont exclus de la comparaison : `Build` les DÉRIVE des titres quand ils manquent,
        // donc la relecture en rend là où la description d'origine n'en avait pas. C'est voulu.
        relu.Should().BeEquivalentTo(UnPlanSimple(), options => options.Excluding(m => m.Name == "Id"));
        relu[0].Groups[0].SubAreas[0].Entity.Should().Be("contoso_dossier");

        // La propriété qui compte vraiment : réécrire ce qu'on vient de lire ne change RIEN. Sans
        // elle, chaque ajout d'une entrée ferait dériver le plan de site un peu plus à chaque
        // passage, et personne ne le verrait avant que la navigation ne bouge toute seule.
        SiteMapBuilder.Build(relu).Should().Be(xml, "re-writing what was just read must be a no-op");
    }

    [Fact]
    public void La_lecture_accepte_l_attribut_Title_deprecie_que_le_maker_portal_ecrit()
    {
        // Ce XML n'a pas été produit ici : le maker portal écrit souvent l'attribut déprécié plutôt
        // que l'élément Titles. Le refuser rendrait illisible précisément les plans de site qu'on a
        // le plus besoin de lire — ceux du client.
        const string Ancien =
            """<SiteMap><Area Id="Ventes" Title="Ventes"><Group Id="G" Title="Suivi">"""
            + """<SubArea Id="S" Title="Dossiers" Entity="cts_dossier" /></Group></Area></SiteMap>""";

        var zones = SiteMapBuilder.Parse(Ancien);

        zones.Should().ContainSingle();
        zones[0].Title.Should().Be("Ventes");
        zones[0].Groups[0].Title.Should().Be("Suivi");
        zones[0].Groups[0].SubAreas[0].Title.Should().Be("Dossiers");
        zones[0].Groups[0].SubAreas[0].Entity.Should().Be("cts_dossier");
    }

    [Fact]
    public void Un_XML_illisible_est_refuse_en_le_disant_plutot_que_rendu_vide()
    {
        // Rendre « aucune zone » sur un XML cassé ferait conclure que l'app n'a pas de navigation —
        // et le pas suivant serait de la remplacer.
        var act = () => SiteMapBuilder.Parse("<SiteMap><Area>");

        act.Should().Throw<SiteMapException>().WithMessage("*not valid XML*");
    }

    [Fact]
    public void Un_document_sans_element_SiteMap_est_refuse_en_nommant_ce_qu_on_a_trouve()
    {
        var act = () => SiteMapBuilder.Parse("<AppModule><Name>x</Name></AppModule>");

        act.Should().Throw<SiteMapException>().WithMessage("*root is <AppModule>*");
    }

    [Fact]
    public void Une_sous_zone_SANS_TITRE_le_reste_apres_un_aller_retour()
    {
        // #135 — régression LIVRÉE le 22/08/2026 sur l'app Expense Tracker d'un client. Une sous-zone
        // liée à une table sans titre affiche le NOM DE LA TABLE. `Parse` retombait sur l'Id faute de
        // titre, `Build` l'écrivait comme titre explicite, et le menu du client affichait
        // « subarea_9658fff4 » à la place de « Expense Lines ». Le libellé automatique était détruit
        // par une opération censée être additive.
        //
        // L'absence de titre EST une information. Elle doit survivre à la relecture.
        const string Existant =
            """<SiteMap><Area Id="Expense_Management"><Group Id="G">"""
            + """<SubArea Id="subarea_9658fff4" Entity="contoso_expense" />"""
            + """<SubArea Id="subarea_d9b615bc" Entity="contoso_expensereport" /></Group></Area></SiteMap>""";

        var zones = SiteMapBuilder.Parse(Existant);

        zones[0].Groups[0].SubAreas.Should().AllSatisfy(
            sz => sz.Title.Should().BeNull("un élément sans titre n'a pas de titre — l'Id n'en est pas un"));

        var reecrit = XDocument.Parse(SiteMapBuilder.Build(zones));
        var sousZones = reecrit.Descendants("SubArea").ToList();

        sousZones.Should().HaveCount(2);
        sousZones.Should().AllSatisfy(sz => sz.Element("Titles").Should().BeNull(
            "réécrire un titre là où il n'y en avait pas fige le libellé et efface celui de la table"));
        sousZones.Should().AllSatisfy(sz => sz.Attribute("Title").Should().BeNull());

        // Les identifiants, eux, sont préservés : c'est ce qui rattache la sous-zone à l'existant.
        sousZones.Select(sz => sz.Attribute("Id")!.Value)
            .Should().BeEquivalentTo(["subarea_9658fff4", "subarea_d9b615bc"]);
    }

    [Fact]
    public void Une_zone_sans_titre_NI_identifiant_est_refusee_en_le_disant()
    {
        // Le pendant : on ne peut plus deviner un Id depuis un titre absent, donc une description
        // neuve qui n'a ni l'un ni l'autre doit être refusée plutôt que nommée au hasard.
        var act = () => SiteMapBuilder.Build(
            [new SiteMapArea(null, [new SiteMapGroup("G", [new SiteMapSubArea("S", "contoso_dossier")])])]);

        act.Should().Throw<SiteMapException>().WithMessage("*neither a title nor an id*");
    }

    [Fact]
    public void Un_plan_vide_est_refuse_a_la_lecture()
    {
        var act = () => SiteMapBuilder.Parse("   ");

        act.Should().Throw<SiteMapException>().WithMessage("*empty*");
    }
}
