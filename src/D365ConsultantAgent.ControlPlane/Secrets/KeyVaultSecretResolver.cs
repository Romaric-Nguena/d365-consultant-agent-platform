using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Résout un secret depuis le **coffre Key Vault d'une ESN** (F-605, ADR-006 étape 4). L'URI du
/// coffre vient de l'entité ESN (jamais de l'appelant) : un résolveur lié au coffre de l'ESN A ne
/// peut, par construction, pas lire le coffre de l'ESN B — c'est l'isolation. Un pointeur introuvable
/// dans le coffre (ou un pointeur de style configuration, avec <c>:</c>) retombe sur le
/// <paramref name="_fallback"/> (config d'hôte) : rétro-compatible.
///
/// Aucune dépendance nouvelle : jeton via <see cref="DefaultAzureCredential"/> (identité managée en
/// prod) et appel **REST** du coffre via <see cref="HttpClient"/>. La lecture (<c>fetch</c>) est
/// injectable pour les tests.
/// </summary>
public sealed class KeyVaultSecretResolver : ISecretResolver
{
    private const string ApiVersion = "7.4";

    private readonly string _vaultUri;
    private readonly ISecretResolver _fallback;
    private readonly Func<Uri, string?> _fetch;

    public KeyVaultSecretResolver(string vaultUri, ISecretResolver fallback, Func<Uri, string?>? fetch = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultUri);
        _vaultUri = vaultUri.TrimEnd('/');
        _fallback = fallback;
        _fetch = fetch ?? DefaultFetch;
    }

    public string? Resolve(string secretRef)
    {
        if (string.IsNullOrWhiteSpace(secretRef))
        {
            return null;
        }

        // Les noms de secrets Key Vault n'acceptent que [0-9a-zA-Z-] : un pointeur de style config
        // (« Section:Clé ») n'est pas un nom de coffre → on ne tente rien, on retombe sur la config.
        if (IsValidSecretName(secretRef))
        {
            var value = ResolveFromVault(secretRef);
            if (value is not null)
            {
                return value;
            }
        }

        return _fallback.Resolve(secretRef);
    }

    /// <summary>
    /// Lecture du coffre, **mémorisée quelques minutes**. <see cref="Resolve"/> est synchrone et fait
    /// donc de l'I/O réseau bloquante (jeton + appel REST) : sur un plan App Service à un seul cœur,
    /// répéter cet appel à chaque écran de la console bloquait des threads du pool plus vite qu'il
    /// n'en crée (≈ un par demi-seconde), et les requêtes s'empilaient — d'où des chargements de
    /// plusieurs dizaines de secondes signalés le 27/07.
    ///
    /// Le TTL reste court pour qu'une rotation de secret soit prise en compte sans redémarrage ; les
    /// échecs ne sont pas mémorisés, sinon un coffre momentanément injoignable condamnerait le client
    /// pour toute la durée du cache.
    /// </summary>
    private string? ResolveFromVault(string secretRef)
    {
        var key = $"{_vaultUri}/{secretRef}";
        if (Cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.ReadAtUtc < CacheTtl)
        {
            return cached.Value;
        }

        var value = _fetch(new Uri($"{_vaultUri}/secrets/{Uri.EscapeDataString(secretRef)}?api-version={ApiVersion}"));
        if (value is not null)
        {
            Cache[key] = (value, DateTimeOffset.UtcNow);
        }

        return value;
    }

    /// <summary>
    /// Version **non bloquante** (proposition #33) : même chaîne, mais l'acquisition du jeton et
    /// l'appel au coffre n'immobilisent plus un thread du pool. C'est le correctif de fond dont la
    /// mémorisation du 27/07 n'était que l'atténuation.
    /// </summary>
    public async Task<string?> ResolveAsync(string secretRef, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretRef))
        {
            return null;
        }

        if (IsValidSecretName(secretRef))
        {
            var key = $"{_vaultUri}/{secretRef}";
            if (Cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.ReadAtUtc < CacheTtl)
            {
                return cached.Value;
            }

            var uri = new Uri($"{_vaultUri}/secrets/{Uri.EscapeDataString(secretRef)}?api-version={ApiVersion}");
            // Le `fetch` injecté (tests) reste synchrone : on ne le rend pas asynchrone de force,
            // il ne fait aucune I/O. Seul le chemin réel bascule en asynchrone.
            var value = ReferenceEquals(_fetch, (Func<Uri, string?>)DefaultFetch)
                ? await DefaultFetchAsync(uri, cancellationToken)
                : _fetch(uri);

            if (value is not null)
            {
                Cache[key] = (value, DateTimeOffset.UtcNow);
                return value;
            }
        }

        return await _fallback.ResolveAsync(secretRef, cancellationToken);
    }

    private static async Task<string?> DefaultFetchAsync(Uri secretUri, CancellationToken cancellationToken)
    {
        try
        {
            var token = await Credential.GetTokenAsync(
                new TokenRequestContext(["https://vault.azure.net/.default"]), cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, secretUri);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.Token);
            using var response = await Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return document.RootElement.TryGetProperty("value", out var value) ? value.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or AuthenticationFailedException)
        {
            // Coffre injoignable / secret absent : on ne fait pas échouer la résolution, on retombe.
            return null;
        }
    }

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string, (string Value, DateTimeOffset ReadAtUtc)> Cache = new(StringComparer.Ordinal);

    internal static bool IsValidSecretName(string name) =>
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static readonly DefaultAzureCredential Credential = new();
    private static readonly HttpClient Http = new();

    private static string? DefaultFetch(Uri secretUri)
    {
        try
        {
            var token = Credential.GetToken(new TokenRequestContext(["https://vault.azure.net/.default"]), default);
            using var request = new HttpRequestMessage(HttpMethod.Get, secretUri);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.Token);
            using var response = Http.Send(request);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var stream = response.Content.ReadAsStream();
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.TryGetProperty("value", out var value) ? value.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or AuthenticationFailedException)
        {
            // Coffre injoignable / secret absent : on ne fait pas échouer la résolution, on retombe.
            return null;
        }
    }
}
