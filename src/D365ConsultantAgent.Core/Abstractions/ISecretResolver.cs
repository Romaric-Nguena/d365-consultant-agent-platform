namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Résout un **pointeur** de secret (jamais une valeur — I9) en sa valeur, ou <c>null</c> s'il est
/// inconnu. Point d'indirection unique de la résolution des secrets : par défaut la configuration
/// d'hôte (user-secrets / Key Vault mutualisé), et — pour l'isolation par ESN (F-605) — le **coffre
/// de l'ESN**. Le choix du coffre n'est jamais fait par l'appelant : il découle de l'ESN, résolue
/// côté serveur depuis l'annuaire du jeton.
/// </summary>
public interface ISecretResolver
{
    string? Resolve(string secretRef);

    /// <summary>
    /// Version **non bloquante** de <see cref="Resolve"/> (proposition #33).
    ///
    /// <para><see cref="Resolve"/> est synchrone alors que certaines implémentations font de l'I/O
    /// réseau (jeton + appel REST du coffre) : sur un plan à un seul cœur, cela bloque des threads du
    /// pool plus vite qu'il n'en crée et fait s'empiler les requêtes. La mémorisation posée le 27/07
    /// réduit la fréquence du problème, elle ne le supprime pas — le premier appel après expiration
    /// bloque toujours.</para>
    ///
    /// <para>Implémentation par défaut : déléguer au chemin synchrone, pour les résolveurs qui ne
    /// font aucune I/O (configuration d'hôte). Ceux qui en font la **redéfinissent**.</para>
    /// </summary>
    Task<string?> ResolveAsync(string secretRef, CancellationToken cancellationToken = default) =>
        Task.FromResult(Resolve(secretRef));
}
