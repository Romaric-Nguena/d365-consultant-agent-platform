namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Le dépôt de <b>livraison</b> d'un client, et la branche sur laquelle les FIX atterrissent.</summary>
/// <param name="CloneUrl">
/// URL construite par le serveur pour un poste consultant (ADR-016), qui n'a ni organisation, ni
/// projet, ni secret. Nulle en mode direct, où l'appelant la compose depuis sa propre configuration.
/// </param>
public sealed record DeliveryRepo(string Repo, string Branch = "main", string? CloneUrl = null);

/// <summary>
/// Où trouver le dépôt de livraison du client courant. Séparé d'<see cref="ISourceRepoProvider"/> :
/// les sources sont ce qu'on <b>lit</b> pour analyser, la livraison est ce qu'on <b>écrit</b> pour
/// livrer, et un client peut très bien avoir l'un sans l'autre.
/// </summary>
public interface IDeliveryRepoProvider
{
    DeliveryRepo? GetDeliveryRepo();
}

/// <summary>Aucun dépôt de livraison déclaré : les snapshots restent désactivés.</summary>
public sealed class NoDeliveryRepo : IDeliveryRepoProvider
{
    public static readonly NoDeliveryRepo Instance = new();

    public DeliveryRepo? GetDeliveryRepo() => null;
}

/// <summary>
/// Copie de travail du dépôt de personnalisations, d'où partent les snapshots de solution et le
/// rapport de livraison.
///
/// <para><b>Pourquoi une abstraction plutôt qu'un chemin.</b> Jusqu'au 03/08/2026 la destination
/// était <c>D365ConsultantAgent:Snapshots:RepoPath</c> : <b>un seul chemin d'hôte, partagé par tous les
/// clients</b>. C'est exactement le défaut F-707 déjà corrigé pour les dépôts de sources — sur une
/// instance multi-clients, la FIX d'un client se serait déposée dans le dépôt d'un autre. Le
/// laisser en place sur le poste consultant aurait rejoué le même défaut un cran plus loin : un
/// consultant sert plusieurs clients dans la même journée.</para>
///
/// <para><b>L'isolation ne repose pas sur un filtre mais sur l'URL</b> : chaque client a son
/// organisation, son projet et son dépôt, donc un dossier local distinct. Il n'existe aucun chemin
/// par lequel deux clients partageraient une copie.</para>
/// </summary>
public interface ISnapshotWorkspace
{
    /// <summary>
    /// Vrai quand une destination existe pour ce client. Lecture <b>sans effet de bord</b> : elle
    /// répond avant tout clonage, pour que l'appel qui n'a rien à livrer n'aille rien chercher.
    /// </summary>
    bool Enabled { get; }

    /// <summary>Chemin local de la copie, clonée ou rafraîchie à la demande.</summary>
    Task<string> GetWorkingCopyAsync(CancellationToken cancellationToken = default);
}
