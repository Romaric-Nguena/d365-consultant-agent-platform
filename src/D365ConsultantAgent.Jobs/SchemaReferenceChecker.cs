using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Confronte ce que le code NOMME à ce que l'environnement CONTIENT (#84).
///
/// <para><b>La question à laquelle rien ne répondait</b> : « ce code peut-il tourner ici ? ». La
/// compilation ne la pose pas — un nom de colonne est une chaîne. L'enregistrement, le Solution
/// Checker et le contrôle de dépendances non plus. Le 10/08/2026, un plugin référençant une colonne
/// d'un AUTRE environnement est passé par toute la chaîne au vert.</para>
///
/// <para><b>La règle, et pourquoi elle est en deux temps.</b> Un nom inconnu de l'index ne suffit
/// pas : l'index peut être partiel, et beaucoup de chaînes ressemblent à des noms logiques sans en
/// être. On n'avertit donc que si le <b>préfixe</b> est, lui, bien vivant dans l'environnement —
/// c'est ce qui distingue « <c>demo_totalttcdec</c>, écrit pour un autre environnement » de
/// « <c>content_type</c>, qui n'a jamais prétendu être une colonne ».</para>
///
/// <para><b>Un avertissement, pas un refus.</b> Une colonne peut être créée plus loin dans le même
/// ticket, et l'index peut dater. Bloquer sur cette base transformerait un garde-fou utile en
/// obstacle arbitraire ; le nommer suffit à ce que personne ne découvre le problème chez
/// l'utilisateur final.</para>
/// </summary>
public sealed class SchemaReferenceChecker
{
    private readonly IKnowledgeStore _knowledge;

    public SchemaReferenceChecker(IKnowledgeStore knowledge) => _knowledge = knowledge;

    /// <summary>
    /// Les noms cités par l'assembly que l'environnement ne connaît pas, alors que leur préfixe y
    /// existe. Liste vide = rien à signaler, y compris quand l'index est vide (on ne peut alors
    /// rien affirmer, et affirmer quand même serait pire que se taire).
    /// </summary>
    public async Task<IReadOnlyList<string>> UnknownReferencesAsync(
        byte[] assemblyContent, CancellationToken cancellationToken = default)
    {
        var references = SchemaReferenceScan.Candidates(AssemblyStringLiterals.Read(assemblyContent));
        if (references.Count == 0)
        {
            return [];
        }

        var prefixesVivants = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var inconnus = new List<string>();

        foreach (var reference in references)
        {
            if (await ExisteAsync(reference.LogicalName, cancellationToken))
            {
                continue;
            }

            if (!prefixesVivants.TryGetValue(reference.Prefix, out var vivant))
            {
                vivant = await PrefixeVivantAsync(reference.Prefix, cancellationToken);
                prefixesVivants[reference.Prefix] = vivant;
            }

            if (vivant)
            {
                inconnus.Add(reference.LogicalName);
            }
        }

        return inconnus;
    }

    /// <summary>Le message rendu à l'appelant : il nomme, il situe, et il dit quoi faire.</summary>
    public static string Warning(IReadOnlyList<string> unknown) =>
        $"The deployed code cites {unknown.Count} logical name(s) this environment's metadata index "
        + $"does not know: {string.Join(", ", unknown)}. "
        + "A column name being a string, the compiler could not see it. "
        + "Check that they really exist HERE — a plugin written for another environment deploys "
        + "without error and fails on its first run, at the user's. "
        + "If those components are created later in the ticket, or if the metadata snapshot is old, "
        + "this warning does not apply.";

    private async Task<bool> ExisteAsync(string nomLogique, CancellationToken cancellationToken)
    {
        var hits = await _knowledge.SearchAsync(
            new KnowledgeSearchQuery(Text: nomLogique, MaxResults: 5), cancellationToken);

        return hits.Any(h => string.Equals(h.Name, nomLogique, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Ce préfixe existe-t-il dans l'environnement ? On cherche le préfixe seul et on regarde si
    /// un composant le porte : c'est ce qui fait la différence entre un nom de schéma manquant et
    /// une chaîne qui lui ressemble par hasard.
    /// </summary>
    private async Task<bool> PrefixeVivantAsync(string prefixe, CancellationToken cancellationToken)
    {
        var hits = await _knowledge.SearchAsync(
            new KnowledgeSearchQuery(Text: prefixe, MaxResults: 25), cancellationToken);

        return hits.Any(h => h.Name.StartsWith($"{prefixe}_", StringComparison.OrdinalIgnoreCase));
    }
}
