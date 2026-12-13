using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>Ce que la source d'une app canvas ne permet pas de faire, dit plutôt que subi.</summary>
public sealed class CanvasYamlException(string message) : Exception(message);

/// <summary>Un patch appliqué à un <c>.pa.yaml</c> : le fichier réécrit, et l'ancienne formule.</summary>
public sealed record CanvasYamlPatchResult(string Content, string PreviousFormula);

/// <summary>
/// Patch <b>ciblé</b> d'un fichier source d'application canvas (<c>.pa.yaml</c>) — ADR-022.
///
/// <para><b>Pourquoi un patch TEXTUEL et non un parse/réécriture.</b> Deux raisons, et aucune n'est
/// la paresse. (1) Le schéma <c>pa.yaml</c> est <b>en développement actif</b> — Microsoft écrit
/// « the content may be incomplete and subject to change » : désérialiser puis resérialiser avec un
/// modèle à nous ferait perdre, en silence, tout ce que notre modèle ne connaît pas encore.
/// (2) Réécrire le fichier entier produirait exactement le <b>diff bruyant</b> que ce format existe
/// pour éviter, et rendrait la relecture en pull request illisible. Une substitution sur une seule
/// ligne laisse le reste du fichier <b>octet pour octet</b> identique.</para>
///
/// <para><b>Où l'invariant I1 tient.</b> Comme pour les flux : le modèle ne produit pas de source. Il
/// <b>désigne</b> un contrôle et une propriété par leur nom et fournit <b>une formule Power Fx</b> ;
/// le serveur localise la ligne et la remplace. Il ne crée ni contrôle, ni écran, ni propriété.</para>
///
/// <para><b>Ce qui est refusé, et pourquoi c'est vérifiable</b> : un contrôle absent, une propriété
/// absente (dans ce format, une propriété non écrite est une propriété <b>à sa valeur par défaut</b> ;
/// l'ajouter serait modifier la structure, pas une valeur), une formule ne commençant pas par
/// <c>=</c> (le schéma impose <c>^=.*</c>), une formule multiligne, un nom de contrôle ambigu, et un
/// fichier contenant un <b>code component</b>.</para>
/// </summary>
public static class CanvasYamlPatch
{
    /// <summary>Une ligne de propriété : indentation, nom, puis la formule.</summary>
    private static readonly Regex LigneDePropriete = new(
        @"^(?<indent>\s*)(?<nom>[A-Za-z_][A-Za-z0-9_]*)\s*:\s*(?<valeur>.*)$", RegexOptions.Compiled);

    /// <summary>Une ligne de contrôle : « - Nom: » dans une séquence Children, ou « Nom: » d'un écran.</summary>
    private static readonly Regex LigneDeControle = new(
        @"^(?<indent>\s*)(?:-\s*)?(?<nom>[A-Za-z_][A-Za-z0-9_]*)\s*:\s*$", RegexOptions.Compiled);

    private static readonly Regex TypeDeControle = new(
        @"^\s*Control\s*:\s*(?<type>\S+)\s*$", RegexOptions.Compiled);

    public static CanvasYamlPatchResult PatchProperty(
        string? content, string controlName, string propertyName, string formula)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new CanvasYamlException("This source file is empty: there is nothing to patch.");
        }

        // Le schema impose ^=.* pour toute formule. Une valeur qui n'en est pas une casserait l'app,
        // et la casserait au CHARGEMENT — donc loin d'ici.
        if (!formula.StartsWith('='))
        {
            throw new CanvasYamlException(
                $"Formula '{formula}' does not start with '='. In canvas source, every property "
                + "value is a Power Fx formula and starts with '=' — the schema requires it. Write "
                + "'=\"Hello\"' for a literal text, for instance.");
        }

        if (formula.Contains('\n'))
        {
            throw new CanvasYamlException(
                "This formula spans several lines. A targeted patch replaces one line only: "
                + "rewriting a block would amount to rewriting part of the screen, and the result "
                + "would no longer be reviewable in a pull request. Edit this screen in Power Apps "
                + "Studio.");
        }

        var lignes = content.ReplaceLineEndings("\n").Split('\n');
        RefuserSiCodeComponent(lignes);

        var (debut, indentation) = TrouverControle(lignes, controlName);
        var ligneCible = TrouverPropriete(lignes, debut, indentation, controlName, propertyName);

        var correspondance = LigneDePropriete.Match(lignes[ligneCible]);
        var ancienne = correspondance.Groups["valeur"].Value.Trim();

        lignes[ligneCible] = $"{correspondance.Groups["indent"].Value}{propertyName}: {formula}";

        // On restitue les fins de ligne d'origine : changer CRLF en LF sur tout un fichier ferait
        // un diff de la taille du fichier pour un changement d'une ligne.
        var separateur = content.Contains("\r\n") ? "\r\n" : "\n";
        return new CanvasYamlPatchResult(string.Join(separateur, lignes), ancienne);
    }

    /// <summary>
    /// Refuse un fichier portant un <b>code component</b> (PCF).
    ///
    /// <para>Microsoft est explicite : éditer le <c>.pa.yaml</c> d'une app qui en contient
    /// « prevent the app from running ». La détection est une <b>heuristique de forme</b> — un type
    /// de contrôle first-party est un identifiant simple (<c>Label</c>, <c>Button</c>), un code
    /// component porte un nom qualifié avec un point (<c>prefixe_Espace.Controle</c>). On refuse donc
    /// sur le doute, et le refus est borné <b>au fichier</b> : les autres écrans restent
    /// modifiables. Le coût d'un faux positif est un renvoi vers Studio ; celui d'un faux négatif est
    /// une application qui ne démarre plus.</para>
    /// </summary>
    private static void RefuserSiCodeComponent(string[] lignes)
    {
        foreach (var ligne in lignes)
        {
            if (TypeDeControle.Match(ligne) is { Success: true } m)
            {
                // « Label@2.3.1 » : la version porte des points, on la retire avant de juger.
                var type = m.Groups["type"].Value.Split('@')[0];
                if (type.Contains('.'))
                {
                    throw new CanvasYamlException(
                        $"This file holds control '{type}', whose qualified name indicates a code "
                        + "component (PCF). Editing the source of an app that contains one stops it "
                        + "from running — Microsoft says so explicitly. Edit this screen in Power Apps "
                        + "Studio. The app's other screens stay editable here.");
                }
            }
        }
    }

    private static (int Debut, int Indentation) TrouverControle(string[] lignes, string controlName)
    {
        var trouves = new List<(int Ligne, int Indentation)>();

        for (var i = 0; i < lignes.Length; i++)
        {
            if (LigneDeControle.Match(lignes[i]) is { Success: true } m
                && m.Groups["nom"].Value == controlName)
            {
                trouves.Add((i, m.Groups["indent"].Value.Length));
            }
        }

        if (trouves.Count == 0)
        {
            var noms = lignes
                .Select(l => LigneDeControle.Match(l))
                .Where(m => m.Success)
                .Select(m => m.Groups["nom"].Value)
                .Where(n => n is not ("Properties" or "Children" or "Screens" or "App" or "EditorState"))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            throw new CanvasYamlException(
                $"No control named '{controlName}' in this file. Controls present: "
                + (noms.Count == 0 ? "none" : string.Join(", ", noms.Select(n => $"'{n}'")))
                + ". The names are the ones from Power Apps Studio — read the file rather than "
                + "guessing them.");
        }

        if (trouves.Count > 1)
        {
            throw new CanvasYamlException(
                $"Name '{controlName}' appears {trouves.Count} times in this file: there is no way "
                + "to tell which one to patch, and picking one at random would change the wrong "
                + "control with nothing to say so. Rename them in Studio, or edit them there.");
        }

        return trouves[0];
    }

    private static int TrouverPropriete(
        string[] lignes, int debut, int indentation, string controlName, string propertyName)
    {
        var dansProprietes = false;
        var indentationProprietes = -1;

        for (var i = debut + 1; i < lignes.Length; i++)
        {
            var ligne = lignes[i];
            if (ligne.Trim().Length == 0)
            {
                continue;
            }

            var indentCourante = ligne.Length - ligne.TrimStart().Length;

            // On est sorti du bloc du controle : la propriete n'y etait pas.
            if (indentCourante <= indentation)
            {
                break;
            }

            var m = LigneDePropriete.Match(ligne);
            if (!m.Success)
            {
                continue;
            }

            var nom = m.Groups["nom"].Value;

            if (nom == "Properties" && m.Groups["valeur"].Value.Trim().Length == 0)
            {
                dansProprietes = true;
                indentationProprietes = indentCourante;
                continue;
            }

            // Un bloc frere (Children, Layout...) referme Properties.
            if (dansProprietes && indentCourante <= indentationProprietes)
            {
                dansProprietes = false;
            }

            if (dansProprietes && nom == propertyName && indentCourante == indentationProprietes + 2)
            {
                return i;
            }
        }

        throw new CanvasYamlException(
            $"Control '{controlName}' has no '{propertyName}' property written in the source. In "
            + "this format, only properties that DIFFER from their default value are written: this "
            + "property is therefore at its default, and adding it would not be a targeted patch but "
            + "a change to the structure. Do it in Power Apps Studio.");
    }
}
