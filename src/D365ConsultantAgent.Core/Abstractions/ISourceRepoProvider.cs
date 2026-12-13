namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Un dépôt de code source d'un client, et la branche à indexer.
///
/// <para><see cref="CloneUrl"/> est renseignée quand la connexion Azure DevOps du client est connue.
/// Elle existe pour le <b>runner mince</b> (ADR-016) : le poste n'a ni organisation, ni projet, ni
/// secret — il reçoit l'URL toute faite et clone avec les identifiants git du consultant, qui a déjà
/// accès au dépôt de son client. Aucun secret ne descend sur la machine, et le commit porte
/// l'identité de la personne plutôt que celle d'un compte de service.</para>
/// </summary>
public sealed record SourceRepo(string Repo, string Branch, string? CloneUrl = null);

/// <summary>
/// Donne les dépôts de **code source** déclarés par le client courant (F-707) — plugins, web
/// resources — distincts du dépôt de **livraison** où atterrissent les PR de solutions.
///
/// <para>Cette abstraction existe pour que <c>D365ConsultantAgent.Knowledge</c> n'ait pas à connaître la forme
/// de la <c>ConnectionsJson</c> ni le registre des tenants : l'hôte branche l'implémentation qui sait
/// résoudre le client courant, exactement comme pour la passerelle Dataverse et le WorkTracker.</para>
/// </summary>
public interface ISourceRepoProvider
{
    IReadOnlyList<SourceRepo> GetSourceRepos();
}

/// <summary>
/// Aucun dépôt déclaré. Défaut délibéré : un hôte qui n'a pas branché de fournisseur retombe sur la
/// configuration d'instance historique plutôt que d'échouer (zéro régression mono-client).
/// </summary>
public sealed class NoSourceRepos : ISourceRepoProvider
{
    public static readonly NoSourceRepos Instance = new();

    public IReadOnlyList<SourceRepo> GetSourceRepos() => [];
}
