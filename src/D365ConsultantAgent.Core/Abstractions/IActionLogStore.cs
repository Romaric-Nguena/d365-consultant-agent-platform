using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Append-only journal of tool calls (invariant I5). Deliberately exposes no update
/// and no delete: the journal is immutable by design and by contract.
/// </summary>
public interface IActionLogStore
{
    Task<ActionLogEntry> AppendAsync(ActionLogEntry entry, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Nom du dernier tool d'écriture ayant réussi depuis <paramref name="sinceUtc"/>, ou null si
    /// aucun.
    ///
    /// <para>Sert à savoir si la base de connaissance est <b>certainement</b> périmée (#56) : l'âge
    /// d'un instantané ne fait que le présumer, alors qu'une écriture postérieure le prouve — et
    /// c'est D365ConsultantAgent lui-même qui l'a provoquée. Rendre le nom du tool plutôt qu'un compte permet
    /// de le dire à l'appelant : « create_column a écrit depuis » se lit, « 3 » se devine.</para>
    /// </summary>
    Task<string?> LastWriteToolSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken = default);
}
