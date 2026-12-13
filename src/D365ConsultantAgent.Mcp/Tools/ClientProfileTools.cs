using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Npgsql;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class ClientProfileTools
{
    private readonly IClientProfileRepository _repository;
    private readonly ITenantContext _tenant;
    private readonly D365ConsultantAgent.Core.Domain.EsnProfileOptions _esn;
    private readonly IServiceProvider? _services;

    /// <param name="services">
    /// Résolu <b>tardivement</b>, et c'est délibéré (#93). Construire un
    /// <see cref="ISourceRepoProvider"/> lit les connexions du tenant dans la base de contrôle :
    /// l'injecter par le constructeur ferait échouer l'activation du tool pour un tenant non
    /// provisionné, <b>avant</b> le try/catch qui transforme ce cas en message propre. Le défaut est
    /// revenu en vert dans la suite le 15/08/2026, sur un test qui existait déjà.
    /// </param>
    public ClientProfileTools(
        IClientProfileRepository repository,
        ITenantContext tenant,
        D365ConsultantAgent.Core.Domain.EsnProfileOptions? esn = null,
        IServiceProvider? services = null)
    {
        _repository = repository;
        _tenant = tenant;
        _esn = esn ?? new D365ConsultantAgent.Core.Domain.EsnProfileOptions();
        _services = services;
    }

    /// <summary>
    /// L'etat des depots declares, en meilleur effort : ce controle informe, il ne doit jamais
    /// empecher de lire un profil client. Une panne d'Azure DevOps rendrait « non verifie », pas
    /// une erreur.
    /// </summary>
    private async Task<IReadOnlyList<SourceRepoStatus>> SourceReposAsync(CancellationToken cancellationToken)
    {
        var declares = (_services?.GetService(typeof(ISourceRepoProvider)) as ISourceRepoProvider
            ?? NoSourceRepos.Instance).GetSourceRepos();
        var tracker = _services?.GetService(typeof(IWorkTracker)) as IWorkTracker;
        var etats = new List<SourceRepoStatus>(declares.Count);

        foreach (var source in declares)
        {
            bool? existe = null;
            if (tracker is not null)
            {
                try
                {
                    existe = await tracker.RepositoryExistsAsync(source.Repo, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    existe = null;
                }
            }

            etats.Add(new SourceRepoStatus(
                source.Repo,
                source.Branch ?? string.Empty,
                existe switch { true => "ok", false => "introuvable", _ => "non verifie" }));
        }

        return etats;
    }

    [McpServerTool(Name = "get_client_profile")]
    [Description("Returns the client profile of the current tenant (publisher whitelist and default, write scope, suspension state), the ESN-level defaults it inherits, and — most importantly before planning — namingConventions: the DECLARED SOURCE REPOS with their verified status (an 'introuvable' one must be created by someone entitled to — D365ConsultantAgent reads and pushes, it never creates a repository in a client's project), and the rules ACTUALLY enforced on schema names, resolved over the 3 levels (product coded rules, then ESN defaults, then client overrides), keyed by column type and already expressed with this client's prefix. Read them before naming anything: a violation is refused at write time, and a refusal after plan approval invalidates the plan.")]
    public async Task<ClientProfileResult> GetClientProfileAsync(CancellationToken cancellationToken)
    {
        try
        {
            var profile = await _repository.GetAsync(cancellationToken);
            if (profile is null)
            {
                throw new McpException(
                    $"No client profile is configured for tenant '{_tenant.TenantSchema}'. " +
                    "Provision the tenant and create its profile first (admin console, F-401).");
            }

            // Resolution des TROIS niveaux, dans l'ordre du modele : regles codees du produit,
            // puis defauts de l'ESN, puis surcharges du client. C'est exactement ce que la garde
            // d'ecriture applique — on rend donc la regle telle qu'elle sera appliquee, pas une
            // copie qui pourrait deriver.
            var conventions = D365ConsultantAgent.Core.Domain.NamingConventions
                .FromLayers(_esn.NamingConventionsJson, profile.NamingConventionsJson)
                // Le prefixe reste un marqueur : sa vraie valeur vient de l'editeur Dataverse
                // (`list_publishers`, ou le resultat de `create_fix_solution`), que le profil ne
                // stocke pas. Afficher un prefixe devine serait pire qu'un marqueur — il serait
                // recopie tel quel dans un nom de colonne.
                .Describe(prefix: "<prefix>");

            return new ClientProfileResult(
                await SourceReposAsync(cancellationToken),
                profile.Id,
                profile.Name,
                profile.DefaultPublisher,
                profile.AllowedPublishersJson,
                profile.NamingConventionsJson,
                profile.WriteScopeJson,
                profile.IsSuspended,
                profile.ArchivedAtUtc,
                new EsnDefaultsResult(_esn.Name, _esn.NamingConventionsJson),
                conventions);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.UndefinedTable)
        {
            throw new McpException(
                $"Unknown tenant '{_tenant.TenantSchema}': its schema is not provisioned in the control database.");
        }
        catch (NpgsqlException ex)
        {
            throw new McpException(
                $"Control database unavailable for tenant '{_tenant.TenantSchema}': {ex.Message}");
        }
    }
}

/// <summary>
/// Un depot de sources declare pour ce client, et ce qu'on en sait (#93).
/// </summary>
/// <param name="Status">
/// <c>ok</c> : le depot existe. <c>introuvable</c> : il est declare mais n'existe pas dans le projet
/// Azure DevOps — D365ConsultantAgent lit et pousse, il ne CREE pas de depot chez un client, il faut donc le
/// faire creer par quelqu'un qui en a le droit. <c>non verifie</c> : indeterminable (Ado non
/// configure, reseau, droits) — « je ne sais pas » et « il n'existe pas » demandent deux actions
/// differentes, et les confondre ferait chercher un probleme qui n'existe pas.
/// </param>
public sealed record SourceRepoStatus(string Repo, string Branch, string Status);

public sealed record ClientProfileResult(
    /// <summary>
    /// Les depots de code declares, VERIFIES. Un client onboarde sans code source n'a parfois aucun
    /// depot : sans cette ligne, il l'apprenait au premier `create_plugin_branch`, au milieu d'un
    /// ticket, sur une erreur de `git clone`.
    /// </summary>
    IReadOnlyList<SourceRepoStatus> SourceRepos,
    Guid Id,
    string Name,
    string? DefaultPublisher,
    string? AllowedPublishersJson,
    string? NamingConventionsJson,
    string? WriteScopeJson,
    bool IsSuspended,
    /// <summary>Date d'archivage (#82), ou <c>null</c> : archive n'est pas suspendu.</summary>
    DateTime? ArchivedAtUtc,
    EsnDefaultsResult EsnDefaults,
    /// <summary>
    /// Regles de nommage REELLEMENT appliquees, par type de colonne, prefixe deja substitue.
    /// A lire avant de nommer quoi que ce soit : une violation est refusee a l'ecriture, et un
    /// refus survenant apres l'approbation du plan invalide ce plan.
    /// </summary>
    IReadOnlyDictionary<string, string> NamingConventions);

/// <summary>ESN-level defaults inherited by the tenant (#12).</summary>
public sealed record EsnDefaultsResult(string? Name, string? NamingConventionsJson);
