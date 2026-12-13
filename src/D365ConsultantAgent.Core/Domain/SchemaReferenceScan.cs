using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Les noms logiques Dataverse qu'un code compilé prétend utiliser (#84).
///
/// <para><b>Le défaut, constaté le 10/08/2026 en jouant le ticket 199.</b> Une branche de plugin
/// héritait d'un objectif écrit pour un <b>autre</b> environnement : le service écrivait
/// <c>demo_totalttcdec</c>, colonne créée sur env-test2 et <b>inexistante</b> sur env-test4. Déployé
/// tel quel, chaque création de ligne de frais aurait échoué chez l'utilisateur final.</para>
///
/// <para><b>Ce qui compte n'est pas l'erreur, c'est le silence de la chaîne.</b> La compilation
/// passe — un nom de colonne est une chaîne de caractères. L'enregistrement passe. Le Solution
/// Checker passe. Le contrôle de dépendances passe. Rien, nulle part, ne pose la question « ce code
/// peut-il tourner ICI ? ».</para>
///
/// <para><b>Ce que cette classe fait, et ce qu'elle ne fait pas.</b> Elle ne comprend pas le code :
/// elle repère, parmi les chaînes littérales d'une assembly, celles qui ont la <b>forme</b> d'un nom
/// logique. Décider si elles existent demande l'index de métadonnées de l'environnement, et c'est
/// l'affaire de l'appelant. Un contrôle exhaustif des références de schéma dans du C# compilé n'est
/// pas réaliste ; celui-ci attrape le cas qui compte — le nom écrit pour un autre environnement.</para>
/// </summary>
public static class SchemaReferenceScan
{
    /// <summary>
    /// Forme d'un nom logique Dataverse : <c>prefixe_nom</c>, minuscules, chiffres et tirets bas.
    /// Le préfixe fait 2 à 12 caractères — au-delà, ce n'est plus un préfixe d'éditeur.
    /// </summary>
    private static readonly Regex Forme = new(
        @"^(?<prefixe>[a-z][a-z0-9]{1,11})_(?<nom>[a-z0-9][a-z0-9_]{1,58})$", RegexOptions.Compiled);

    /// <summary>
    /// Ce que le code nomme, sous forme de couples (préfixe, nom complet), sans doublon.
    ///
    /// <para>Tout ce qui contient un espace, une majuscule, un point ou un slash est écarté : ce
    /// sont des messages, des chemins, des types .NET — jamais des noms logiques.</para>
    /// </summary>
    public static IReadOnlyList<SchemaReference> Candidates(IEnumerable<string> literals)
    {
        var vus = new HashSet<string>(StringComparer.Ordinal);
        var references = new List<SchemaReference>();

        foreach (var brut in literals ?? [])
        {
            var texte = brut?.Trim();
            if (string.IsNullOrEmpty(texte) || !vus.Add(texte))
            {
                continue;
            }

            var correspondance = Forme.Match(texte);
            if (correspondance.Success)
            {
                references.Add(new SchemaReference(correspondance.Groups["prefixe"].Value, texte));
            }
        }

        return references;
    }
}

/// <summary>Un nom logique cité par le code : son préfixe d'éditeur, et le nom complet.</summary>
public sealed record SchemaReference(string Prefix, string LogicalName);
