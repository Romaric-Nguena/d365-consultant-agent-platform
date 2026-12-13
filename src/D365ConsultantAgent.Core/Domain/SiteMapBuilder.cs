using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>Une sous-zone : une entrée de navigation, vers une table ou vers une URL.</summary>
/// <param name="Entity">Nom logique de la table. Sa vue par défaut s'affiche.</param>
/// <param name="Url">Alternative à <paramref name="Entity"/> : une page.</param>
/// <param name="Title">
/// Le libellé affiché. <b>Peut être absent</b>, et c'est une valeur, pas un oubli (#135) : une
/// sous-zone liée à une table sans titre prend le nom d'affichage de la table. Lui inventer un
/// titre à la relecture remplacerait ce libellé automatique par du texte figé.
/// </param>
public sealed record SiteMapSubArea(string? Title, string? Entity = null, string? Url = null, string? Id = null);

/// <summary>Un groupe de sous-zones dans le volet de navigation.</summary>
public sealed record SiteMapGroup(string? Title, IReadOnlyList<SiteMapSubArea> SubAreas, string? Id = null);

/// <summary>Une zone : le premier niveau de navigation de l'application.</summary>
public sealed record SiteMapArea(string? Title, IReadOnlyList<SiteMapGroup> Groups, string? Id = null);

/// <summary>
/// Construit le <c>SiteMapXml</c> d'une application model-driven à partir d'une description
/// <b>sémantique</b> (L10a).
///
/// <para><b>C'est ici que l'invariant I1 se tient.</b> Le plan de site est du XML, et c'est
/// précisément pour cela que le modèle ne l'écrit pas : il décrit des zones, des groupes et des
/// sous-zones ; le serveur produit le XML et refuse ce qui ne tient pas. Même partage que
/// <c>patch_form</c> pour le FormXml.</para>
///
/// <para><b>Deux pièges que le schéma officiel révèle</b>, vérifiés sur Learn le 16/08/2026 :</para>
/// <list type="bullet">
///   <item><description>l'attribut <c>Id</c> est <b>obligatoire</b> sur Area, Group et SubArea, et
///   restreint à <c>[a-zA-Z0-9_]</c> — un titre métier (« Suivi des dossiers ») n'est donc jamais un
///   Id valide. On le dérive, et on garantit son unicité ;</description></item>
///   <item><description>l'attribut <c>Title</c> est <b>déprécié</b> au profit de l'élément
///   <c>Titles/Title</c> porteur d'un <c>LCID</c>. Écrire le raccourci déprécié produirait un plan
///   de site qui fonctionne aujourd'hui et se dégrade à la première localisation.</description></item>
/// </list>
/// </summary>
public static class SiteMapBuilder
{
    /// <summary>Français. Le LCID est obligatoire dans le schéma ; il n'y a pas de défaut implicite.</summary>
    public const int DefaultLcid = 1036;

    private static readonly Regex IdValide = new("^[a-zA-Z0-9_]+$", RegexOptions.Compiled);

    /// <summary>
    /// Rend le XML du plan de site, ou lève <see cref="SiteMapException"/> en nommant ce qui cloche.
    /// </summary>
    public static string Build(IReadOnlyList<SiteMapArea> areas, int lcid = DefaultLcid)
    {
        if (areas is null || areas.Count == 0)
        {
            throw new SiteMapException(
                "A site map with no area navigates nowhere. Describe at least one area, with a "
                + "group and a sub-area pointing at a table.");
        }

        var idsZones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var siteMap = new XElement("SiteMap");

        foreach (var zone in areas)
        {
            var idZone = ResoudreId(zone.Id, zone.Title, "zone", idsZones);
            var elementZone = new XElement("Area", new XAttribute("Id", idZone), Titres(zone.Title, lcid));

            if (zone.Groups is null || zone.Groups.Count == 0)
            {
                throw new SiteMapException(
                    $"Area '{zone.Title}' has no group: it would show up empty.");
            }

            // Le schéma exige l'unicité des Id de groupe DANS une zone, pas globalement.
            var idsGroupes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var groupe in zone.Groups)
            {
                var idGroupe = ResoudreId(groupe.Id, groupe.Title, "groupe", idsGroupes);
                var elementGroupe = new XElement("Group", new XAttribute("Id", idGroupe), Titres(groupe.Title, lcid));

                if (groupe.SubAreas is null || groupe.SubAreas.Count == 0)
                {
                    throw new SiteMapException(
                        $"Group '{groupe.Title}' (area '{zone.Title}') has no sub-area: there "
                        + "would be nothing to open.");
                }

                var idsSousZones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sousZone in groupe.SubAreas)
                {
                    elementGroupe.Add(ConstruireSousZone(sousZone, groupe, lcid, idsSousZones));
                }

                elementZone.Add(elementGroupe);
            }

            siteMap.Add(elementZone);
        }

        return siteMap.ToString(SaveOptions.None);
    }

    /// <summary>
    /// L'inverse de <see cref="Build"/> : relit un <c>SiteMapXml</c> et en rend la description
    /// sémantique (#124).
    ///
    /// <para><b>Pourquoi elle existe</b> : sans elle, <c>set_app_sitemap</c> était un tool
    /// destructif sans lecture en face — écrire revenait à remplacer une navigation qu'on n'avait
    /// pas pu regarder. C'est aussi ce qui rend une opération ADDITIVE possible : lire, insérer,
    /// réécrire.</para>
    ///
    /// <para><b>Tolérante là où <see cref="Build"/> est stricte</b>, et c'est voulu : ce XML n'a pas
    /// été produit ici. Le maker portal écrit souvent l'attribut <c>Title</c> déprécié plutôt que
    /// l'élément <c>Titles</c> — on accepte les deux en lecture, on n'émet que le second. De même,
    /// un groupe ou une sous-zone vide est rendu tel quel : refuser une navigation existante parce
    /// qu'elle ne nous plaît pas empêcherait justement de la corriger.</para>
    /// </summary>
    public static IReadOnlyList<SiteMapArea> Parse(string siteMapXml)
    {
        if (string.IsNullOrWhiteSpace(siteMapXml))
        {
            throw new SiteMapException("The site map is empty: there is nothing to read.");
        }

        XElement racine;
        try
        {
            racine = XElement.Parse(siteMapXml);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new SiteMapException($"The site map is not valid XML: {ex.Message}");
        }

        // La racine est <SiteMap>, mais un export peut l'envelopper — on la retrouve plutôt que de
        // supposer, sinon la lecture rendrait zéro zone sans rien dire.
        var siteMap = racine.Name.LocalName == "SiteMap"
            ? racine
            : racine.Descendants().FirstOrDefault(e => e.Name.LocalName == "SiteMap")
                ?? throw new SiteMapException(
                    $"No <SiteMap> element found (root is <{racine.Name.LocalName}>).");

        return [.. siteMap.Elements("Area").Select(zone => new SiteMapArea(
            LireTitre(zone),
            [.. zone.Elements("Group").Select(groupe => new SiteMapGroup(
                LireTitre(groupe),
                [.. groupe.Elements("SubArea").Select(sousZone => new SiteMapSubArea(
                    LireTitre(sousZone),
                    Vide(sousZone.Attribute("Entity")?.Value),
                    Vide(sousZone.Attribute("Url")?.Value),
                    Vide(sousZone.Attribute("Id")?.Value)))],
                Vide(groupe.Attribute("Id")?.Value)))],
            Vide(zone.Attribute("Id")?.Value)))];
    }

    private static string? Vide(string? valeur) => string.IsNullOrWhiteSpace(valeur) ? null : valeur.Trim();

    /// <summary>
    /// Le titre, dans l'ordre de préséance du schéma : l'élément <c>Titles</c> d'abord, l'attribut
    /// <c>Title</c> déprécié ensuite. À défaut, l'Id — un élément sans titre existe dans la nature,
    /// et le rendre anonyme empêcherait de le désigner.
    /// </summary>
    private static string? LireTitre(XElement element)
    {
        var titres = element.Element("Titles");
        var premier = titres?.Elements("Title").FirstOrDefault(
            t => t.Attribute("LCID")?.Value == DefaultLcid.ToString(System.Globalization.CultureInfo.InvariantCulture))
            ?? titres?.Elements("Title").FirstOrDefault();

        // Pas de repli sur l'Id (#135). L'absence de titre EST l'information : la plateforme affiche
        // alors le nom de la table. Rendre l'Id ferait écrire `subarea_9658fff4` comme libellé.
        return Vide(premier?.Attribute("Title")?.Value)
            ?? Vide(element.Attribute("Title")?.Value);
    }

    private static XElement ConstruireSousZone(
        SiteMapSubArea sousZone, SiteMapGroup groupe, int lcid, HashSet<string> idsPris)
    {
        var aTable = !string.IsNullOrWhiteSpace(sousZone.Entity);
        var aUrl = !string.IsNullOrWhiteSpace(sousZone.Url);

        if (!aTable && !aUrl)
        {
            throw new SiteMapException(
                $"Sub-area '{sousZone.Title}' (group '{groupe.Title}') points at nothing: give "
                + "the table to open, or a URL.");
        }

        if (aTable && aUrl)
        {
            // Le schéma tolère les deux, la plateforme en ignore un — et lequel ne se devine pas.
            // Refuser ici évite un plan de site qui n'ouvre pas ce que le consultant croit.
            throw new SiteMapException(
                $"Sub-area '{sousZone.Title}' gives both a table ({sousZone.Entity}) and a URL. "
                + "Choose one: a table opens its default view, a URL opens a page.");
        }

        var element = new XElement(
            "SubArea",
            new XAttribute("Id", ResoudreId(sousZone.Id, sousZone.Title, "sous-zone", idsPris)),
            Titres(sousZone.Title, lcid));

        if (aTable)
        {
            element.SetAttributeValue("Entity", sousZone.Entity!.Trim().ToLowerInvariant());
        }
        else
        {
            element.SetAttributeValue("Url", sousZone.Url!.Trim());
        }

        return element;
    }

    /// <summary>
    /// L'élément <c>Titles</c>, et non l'attribut <c>Title</c> : ce dernier est déprécié par le
    /// schéma officiel.
    /// </summary>
    /// <summary>
    /// L'élément <c>Titles</c> — ou <b>rien</b> quand il n'y a pas de titre (#135).
    ///
    /// <para>Un élément sans titre n'est pas un élément vide : lié à une table, il affiche le nom de
    /// celle-ci. Écrire un titre à sa place — fût-il dérivé de son identifiant — remplace ce libellé
    /// automatique par du texte figé, et le consultant découvre <c>subarea_9658fff4</c> dans le menu
    /// de son client. Vécu le 22/08/2026 sur l'application Expense Tracker.</para>
    /// </summary>
    private static XElement? Titres(string? titre, int lcid) =>
        string.IsNullOrWhiteSpace(titre)
            ? null
            : new XElement("Titles",
                new XElement("Title", new XAttribute("LCID", lcid), new XAttribute("Title", titre!.Trim())));

    /// <summary>
    /// L'Id : celui qu'on donne s'il est valide, sinon un Id dérivé du titre. En cas de collision,
    /// on suffixe — deux groupes « Suivi » dans deux zones sont légitimes, deux Id identiques au
    /// même niveau ne le sont pas.
    /// </summary>
    private static string ResoudreId(string? demande, string? titre, string quoi, HashSet<string> pris)
    {
        if (string.IsNullOrWhiteSpace(demande) && string.IsNullOrWhiteSpace(titre))
        {
            // Ni identifiant ni titre : on ne saurait ni le nommer ni le désigner. Le cas ne vient
            // pas d'une relecture — `Parse` conserve toujours l'Id existant — mais d'une
            // description neuve incomplète.
            throw new SiteMapException(
                $"A {quoi} has neither a title nor an id: give at least one, or it cannot be named.");
        }

        if (!string.IsNullOrWhiteSpace(demande))
        {
            var propose = demande.Trim();
            if (!IdValide.IsMatch(propose))
            {
                throw new SiteMapException(
                    $"Id '{propose}' of {quoi} is refused by the schema: only letters, digits and "
                    + "underscores are allowed, with no space. Omit it to have it derived from the "
                    + "title.");
            }

            if (!pris.Add(propose))
            {
                throw new SiteMapException(
                    $"Id '{propose}' is used twice at the same level. Ids must be unique among "
                    + "themselves.");
            }

            return propose;
        }

        var racine = Deriver(titre!, quoi);
        var candidat = racine;
        var suffixe = 2;
        while (!pris.Add(candidat))
        {
            candidat = $"{racine}_{suffixe++}";
        }

        return candidat;
    }

    private static string Deriver(string titre, string quoi)
    {
        var sansAccents = string.Concat(titre.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c)
                != System.Globalization.UnicodeCategory.NonSpacingMark));

        var propre = new string([.. sansAccents.Select(c => char.IsLetterOrDigit(c) ? c : '_')])
            .Trim('_');

        while (propre.Contains("__", StringComparison.Ordinal))
        {
            propre = propre.Replace("__", "_", StringComparison.Ordinal);
        }

        if (propre.Length == 0)
        {
            throw new SiteMapException(
                $"Title '{titre}' of {quoi} holds neither a letter nor a digit: no id can be "
                + "derived from it. Give one explicitly.");
        }

        return char.IsDigit(propre[0]) ? "n" + propre : propre;
    }
}

/// <summary>Une description de plan de site que le serveur refuse de transformer en XML.</summary>
public sealed class SiteMapException(string message) : InvalidOperationException(message);
