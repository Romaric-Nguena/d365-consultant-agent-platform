using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Reads a tenant's ClientProfile.ConnectionsJson (F-401). The JSON holds endpoints and
/// secret POINTERS only (I9); secret values are resolved at use time from configuration —
/// user-secrets / environment variables in dev, Key Vault configuration provider in prod.
/// Shape:
/// { "dataverse": { "url", "authMode", "clientId", "username", "secretRef" },
///   "ado": { "orgUrl", "project", "repo", "patSecretRef" } }
/// </summary>
/// <summary>
/// Connexion Azure DevOps d'un client. Ex-tuple à six champs : l'ajout des dépôts de sources en
/// aurait fait un septième positionnel, illisible sur les sites d'appel.
///
/// <para><see cref="SourceRepos"/> désigne les dépôts **de code source** du client (plugins, web
/// resources) à indexer et à analyser — distincts de <see cref="Repo"/>, qui est le dépôt de
/// **livraison** où atterrissent les PR de solutions. Un client peut en avoir plusieurs, et c'est
/// souvent le même que celui de livraison.</para>
/// </summary>
public sealed record TenantAdoConnection(
    string OrgUrl,
    string Project,
    string Repo,
    Func<CancellationToken, Task<string?>> PatProvider,
    string? TargetBranch = null,
    string? DeliveryState = null,
    IReadOnlyList<TenantSourceRepo>? SourceRepos = null);

/// <summary>Un dépôt de code source du client, et la branche à indexer (<c>main</c> par défaut).</summary>
public sealed record TenantSourceRepo(string Repo, string Branch = "main");

public static class TenantConnectionsReader
{
    public static DataverseConnectionOptions? ReadDataverse(string? connectionsJson, ISecretResolver secrets)
    {
        var section = ReadSection(connectionsJson, "dataverse");
        if (section is null || !section.Value.TryGetProperty("url", out var url) || string.IsNullOrWhiteSpace(url.GetString()))
        {
            return null;
        }

        var options = new DataverseConnectionOptions
        {
            Url = url.GetString()!,
            ClientId = GetString(section.Value, "clientId"),
            Username = GetString(section.Value, "username"),
            TenantId = GetString(section.Value, "tenantId"),
        };

        if (Enum.TryParse<DataverseAuthMode>(GetString(section.Value, "authMode"), ignoreCase: true, out var mode))
        {
            options.AuthMode = mode;
        }

        // Proposition #33 : on transporte le **pointeur**, pas la valeur. La résolution est différée
        // au moment d'ouvrir la connexion (asynchrone), au lieu d'être faite ici — car ce code est
        // appelé depuis des fabriques d'injection de dépendances, qui sont synchrones : y résoudre un
        // secret bloquait un thread du pool sur un appel réseau au coffre.
        var secretRef = GetString(section.Value, "secretRef");
        if (!string.IsNullOrWhiteSpace(secretRef))
        {
            options.SecretProvider = ct => secrets.ResolveAsync(secretRef!, ct);
        }

        return options;
    }

    public static TenantAdoConnection? ReadAdo(string? connectionsJson, ISecretResolver secrets)
    {
        var section = ReadSection(connectionsJson, "ado");
        if (section is null)
        {
            return null;
        }

        var orgUrl = GetString(section.Value, "orgUrl");
        var project = GetString(section.Value, "project");
        var repo = GetString(section.Value, "repo");
        // Proposition #33 (incrément 2) : le PAT suit le même chemin que le secret Dataverse — on
        // transporte le **pointeur**, on résout à l'appel. Conséquence assumée : un pointeur
        // irrésoluble ne fait plus renvoyer « aucune connexion ». C'est plus juste — un tenant dont
        // le PAT est cassé retombait silencieusement sur le PAT d'INSTANCE, donc écrivait sous une
        // autre identité ; et ses dépôts de sources disparaissaient sans explication. L'échec se
        // manifeste désormais à l'appel, avec le code d'erreur d'Azure DevOps.
        var patSecretRef = GetString(section.Value, "patSecretRef");
        if (string.IsNullOrWhiteSpace(orgUrl) || string.IsNullOrWhiteSpace(project)
            || string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(patSecretRef))
        {
            return null;
        }

        // F-704 : optionnels, propres au template de process du client (branche cible, état de
        // livraison). Absents → le résolveur hérite des défauts d'instance.
        var targetBranch = GetString(section.Value, "targetBranch");
        var deliveryState = GetString(section.Value, "deliveryState");
        return new TenantAdoConnection(
            orgUrl!, project!, repo!,
            ct => secrets.ResolveAsync(patSecretRef!, ct),
            targetBranch, deliveryState, ReadSourceRepos(section.Value));
    }

    /// <summary>
    /// Dépôts de sources déclarés par le client (F-707). Deux formes acceptées, parce que la console
    /// écrit des objets mais qu'un nom seul reste lisible à la main :
    /// <c>"sourceRepos": ["plugins"]</c> ou <c>[{ "repo": "plugins", "branch": "develop" }]</c>.
    /// Un dépôt sans nom est ignoré plutôt que de faire échouer toute la connexion — un tableau
    /// mal saisi ne doit pas couper la livraison, qui n'a rien à voir avec l'indexation.
    /// </summary>
    private static IReadOnlyList<TenantSourceRepo>? ReadSourceRepos(JsonElement section)
    {
        if (!section.TryGetProperty("sourceRepos", out var repos) || repos.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var result = new List<TenantSourceRepo>();
        foreach (var entry in repos.EnumerateArray())
        {
            var name = entry.ValueKind == JsonValueKind.String ? entry.GetString() : GetString(entry, "repo");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var branch = entry.ValueKind == JsonValueKind.Object ? GetString(entry, "branch") : null;
            result.Add(new TenantSourceRepo(name!.Trim(), string.IsNullOrWhiteSpace(branch) ? "main" : branch!.Trim()));
        }

        // Dédoublonnage sur (dépôt, branche) : indexer deux fois le même contenu doublerait les
        // enregistrements de connaissance sans rien apporter.
        return result.DistinctBy(r => (r.Repo.ToLowerInvariant(), r.Branch.ToLowerInvariant())).ToList();
    }

    private static JsonElement? ReadSection(string? connectionsJson, string name)
    {
        if (string.IsNullOrWhiteSpace(connectionsJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(connectionsJson);
            return document.RootElement.TryGetProperty(name, out var section) && section.ValueKind == JsonValueKind.Object
                ? section.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
