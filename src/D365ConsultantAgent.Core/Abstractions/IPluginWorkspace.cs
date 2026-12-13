namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Donne la **copie de travail** dans laquelle le pipeline plugin écrit, pour le client courant
/// (F-707, incrément 3).
///
/// <para>Elle venait de <c>D365ConsultantAgent:Plugins:RepoPath</c>, un chemin unique de configuration d'hôte :
/// sur une instance multi-client, tous les clients écrivaient donc dans **le même dépôt**. Le risque
/// n'était pas cosmétique — une branche de plugin créée pour le client A pouvait atterrir dans le
/// dépôt du client B, et y être livrée.</para>
///
/// <para>Contrairement à la **lecture** des sources (faite par API REST, sans disque), l'écriture a
/// besoin d'une vraie copie de travail : build, tests et commits s'appuient sur des fichiers. Ces
/// tools sont donc, par construction, **réservés au poste consultant** (alerte #8) — le serveur
/// hébergé n'a ni SDK .NET ni gestionnaire d'identifiants git.</para>
/// </summary>
public interface IPluginWorkspace
{
    /// <summary>
    /// Copie de travail locale du dépôt de sources du client, clonée ou mise à jour à la demande.
    /// Lève une exception explicite si le client n'a déclaré aucun dépôt et qu'aucun chemin d'hôte
    /// n'est configuré.
    /// </summary>
    Task<string> GetWorkingCopyAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Nom du dépôt effectivement retenu pour les plugins, une fois la copie de travail résolue —
    /// <c>null</c> tant que rien n'a été résolu, ou sur le repli mono-client vers un chemin d'hôte.
    ///
    /// <para>Il est rendu à l'appelant (#83) parce qu'un client peut déclarer plusieurs dépôts et
    /// que l'agent n'a aujourd'hui aucun moyen de savoir dans lequel il écrit : il le suppose. Une
    /// supposition juste et une supposition fausse se ressemblent exactement jusqu'à la livraison.</para>
    /// </summary>
    string? SelectedRepo => null;
}
