using Npgsql;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>Une ESN abonnée (annuaire du plan de contrôle, ADR-006 étape 2).</summary>
/// <remarks>
/// Les trois pointeurs de ressources (F-605, ADR-006 étape 4) portent l'**isolation par ESN** là où
/// est le risque : le coffre de ses secrets, le conteneur de ses artefacts, et sa base. Tous
/// **optionnels** : à null, l'ESN retombe sur les ressources d'instance mutualisées — le
/// mono-instance actuel reste inchangé (rétro-compatibilité, zéro régression).
/// </remarks>
public sealed record EsnInfo(
    Guid Id,
    string Name,
    string? EntraTenantId,
    string? NamingConventionsJson,
    DateTime CreatedAtUtc,
    string? KeyVaultUri = null,
    string? BlobContainer = null,
    string? DatabaseName = null,
    int ShortId = 0,
    bool IsSuspended = false);

/// <summary>Une identité (admin/consultant) rattachée à une ESN côté console (F-1005).</summary>
public sealed record EsnIdentity(string IdentityId, string? DisplayName, DateTime CreatedAtUtc);

/// <summary>Routage d'un connecteur d'env : de quoi bâtir l'URL <c>/mcp/{EsnShortId}/{EnvCode}</c> (F-1004).</summary>
public sealed record ConnectorRouting(int EsnShortId, string EnvCode);

/// <summary>
/// Annuaire des ESN (<c>public.ff_esn</c>) et rattachement des clients à leur ESN
/// (<c>public.ff_tenant.esn_id</c>). Vit dans le schéma public, aux côtés de
/// <see cref="TenantRegistry"/> : ce sont les deux seules tables **hors** schémas tenant.
///
/// L'ESN était jusqu'ici de la configuration d'hôte (<c>EsnProfileOptions</c>), ce qui inscrivait
/// « une instance = une ESN » dans le type lui-même. En faire une entité est le préalable à tout
/// le reste : on ne peut pas router une base par ESN tant que l'ESN n'existe pas comme donnée.
///
/// La correspondance <c>entra_tenant_id</c> → ESN est le pivot du multi-ESN : l'annuaire d'origine
/// du jeton désigne l'ESN, sans que l'appelant ait à la déclarer — donc sans qu'il puisse mentir.
/// </summary>
public sealed class EsnRegistry
{
    // Colonnes lues par Read (ordre = indices). Centralisées pour rester alignées entre les requêtes.
    private const string Columns =
        "esn_id, name, entra_tenant_id, naming_conventions_json, created_at_utc, key_vault_uri, blob_container, database_name, short_id, is_suspended";

    // Mêmes colonnes, qualifiées par l'alias `e` — pour les requêtes avec jointure (esn_id/created_at_utc ambigus sinon).
    private const string QualifiedColumns =
        "e.esn_id, e.name, e.entra_tenant_id, e.naming_conventions_json, e.created_at_utc, e.key_vault_uri, e.blob_container, e.database_name, e.short_id, e.is_suspended";

    private readonly string _connectionString;

    // Le schéma ne bouge pas pendant la vie du processus : on le vérifie UNE fois.
    // Avant ce garde-fou, les 14 instructions DDL ci-dessous repartaient à chaque lecture — et comme
    // `GET /api/tenants` interroge l'annuaire une fois par client, afficher la console déclenchait
    // des dizaines d'aller-retours SQL avec pose de verrous : jusqu'à 60 s d'attente en production
    // (constaté le 22/07). Le registre est enregistré en singleton, le drapeau vit donc avec l'app.
    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private volatile bool _ensured;

    public EsnRegistry(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <summary>Crée les objets s'ils manquent. Idempotent, et exécuté **une seule fois** par processus.</summary>
    public async Task EnsureAsync(CancellationToken cancellationToken = default)
    {
        if (_ensured)
        {
            return;
        }

        await _ensureGate.WaitAsync(cancellationToken);
        try
        {
            if (_ensured)
            {
                return;
            }

            await EnsureCoreAsync(cancellationToken);
            _ensured = true;
        }
        finally
        {
            _ensureGate.Release();
        }
    }

    private async Task EnsureCoreAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS public.ff_esn (
                esn_id uuid PRIMARY KEY,
                name text NOT NULL UNIQUE,
                entra_tenant_id text UNIQUE,
                naming_conventions_json text,
                created_at_utc timestamptz NOT NULL DEFAULT now());

            -- F-605 (ADR-006 étape 4) : pointeurs de ressources par ESN, tous optionnels (repli instance).
            ALTER TABLE public.ff_esn ADD COLUMN IF NOT EXISTS key_vault_uri text;
            ALTER TABLE public.ff_esn ADD COLUMN IF NOT EXISTS blob_container text;
            ALTER TABLE public.ff_esn ADD COLUMN IF NOT EXISTS database_name text;

            -- Proposition #29 : suspension au niveau ORGANISATION. La suspension par client (F-401)
            -- coupe un environnement ; celle-ci coupe d'un coup tous les environnements de
            -- l'organisation — impayé, fin de contrat, incident de sécurité.
            ALTER TABLE public.ff_esn ADD COLUMN IF NOT EXISTS is_suspended boolean NOT NULL DEFAULT false;

            -- F-1001 (ADR-015) : ID public court (4 chiffres) porté dans l'URL de connecteur.
            ALTER TABLE public.ff_esn ADD COLUMN IF NOT EXISTS short_id int;
            -- Backfill idempotent des ESN antérieures (n'agit que sur les lignes sans ID).
            WITH numbered AS (
                SELECT esn_id,
                       (SELECT COALESCE(MAX(short_id), 999) FROM public.ff_esn) + ROW_NUMBER() OVER (ORDER BY created_at_utc) AS new_id
                FROM public.ff_esn WHERE short_id IS NULL)
            UPDATE public.ff_esn e SET short_id = n.new_id FROM numbered n WHERE e.esn_id = n.esn_id;
            CREATE UNIQUE INDEX IF NOT EXISTS ux_ff_esn_short_id ON public.ff_esn (short_id);

            CREATE TABLE IF NOT EXISTS public.ff_tenant (
                schema_name text PRIMARY KEY,
                display_name text NOT NULL,
                created_at_utc timestamptz NOT NULL DEFAULT now());

            ALTER TABLE public.ff_tenant ADD COLUMN IF NOT EXISTS esn_id uuid;

            -- F-1002 (ADR-015) : code d'env court porté dans l'URL (unique PAR ESN) + Org Id Dataverse (métadonnée).
            ALTER TABLE public.ff_tenant ADD COLUMN IF NOT EXISTS env_code text;
            ALTER TABLE public.ff_tenant ADD COLUMN IF NOT EXISTS dataverse_org_id text;
            UPDATE public.ff_tenant SET env_code = schema_name WHERE env_code IS NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS ux_ff_tenant_esn_env ON public.ff_tenant (esn_id, env_code);

            -- F-1005 (ADR-015) : rattachement identité → ESN. En annuaire unique, c'est CE rattachement
            -- (pas le tid) qui dit de quelle ESN est un admin/consultant côté console.
            CREATE TABLE IF NOT EXISTS public.ff_identity_esn (
                identity_id text PRIMARY KEY,
                esn_id uuid NOT NULL,
                display_name text,
                created_at_utc timestamptz NOT NULL DEFAULT now());
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Crée l'ESN si elle n'existe pas, sinon la met à jour. Le nom est la clé fonctionnelle.
    /// </summary>
    public async Task<EsnInfo> UpsertAsync(
        string name,
        string? entraTenantId = null,
        string? namingConventionsJson = null,
        CancellationToken cancellationToken = default,
        string? keyVaultUri = null,
        string? blobContainer = null,
        string? databaseName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO public.ff_esn (esn_id, name, entra_tenant_id, naming_conventions_json, key_vault_uri, blob_container, database_name, short_id)
            VALUES (@id, @name, @tid, @conventions, @vault, @container, @database,
                    (SELECT COALESCE(MAX(short_id), 999) + 1 FROM public.ff_esn))
            ON CONFLICT (name) DO UPDATE SET
                entra_tenant_id = COALESCE(EXCLUDED.entra_tenant_id, public.ff_esn.entra_tenant_id),
                naming_conventions_json = COALESCE(EXCLUDED.naming_conventions_json, public.ff_esn.naming_conventions_json),
                key_vault_uri = COALESCE(EXCLUDED.key_vault_uri, public.ff_esn.key_vault_uri),
                blob_container = COALESCE(EXCLUDED.blob_container, public.ff_esn.blob_container),
                database_name = COALESCE(EXCLUDED.database_name, public.ff_esn.database_name)
            RETURNING {Columns}
            """;
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("tid", (object?)entraTenantId ?? DBNull.Value);
        command.Parameters.AddWithValue("conventions", (object?)namingConventionsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("vault", (object?)keyVaultUri ?? DBNull.Value);
        command.Parameters.AddWithValue("container", (object?)blobContainer ?? DBNull.Value);
        command.Parameters.AddWithValue("database", (object?)databaseName ?? DBNull.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Read(reader);
    }

    /// <summary>
    /// Met à jour une ESN **par son identifiant**, ce que <see cref="UpsertAsync"/> ne peut pas faire :
    /// celui-ci est indexé sur le nom (donc incapable de renommer) et fusionne en <c>COALESCE</c>
    /// (donc incapable d'effacer une valeur). Ici les trois champs saisis sont écrits tels quels —
    /// vider l'annuaire Entra ou les conventions d'une ESN doit être possible.
    ///
    /// Les pointeurs de ressources (coffre, conteneur, base) ne sont volontairement pas modifiables :
    /// ils sont produits par le provisionnement, les corriger à la main désignerait des ressources
    /// inexistantes. Renvoie null si l'ESN n'existe pas.
    /// </summary>
    public async Task<EsnInfo?> UpdateAsync(
        Guid id,
        string name,
        string? entraTenantId,
        string? namingConventionsJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE public.ff_esn
            SET name = @name, entra_tenant_id = @tid, naming_conventions_json = @conventions
            WHERE esn_id = @id
            RETURNING {Columns}
            """;
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("tid", (object?)entraTenantId ?? DBNull.Value);
        command.Parameters.AddWithValue("conventions", (object?)namingConventionsJson ?? DBNull.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>
    /// Suspend ou réactive une organisation (proposition #29). La suspension par **client** (F-401)
    /// coupe un environnement ; celle-ci coupe **tous** ceux de l'organisation d'un seul geste —
    /// impayé, fin de contrat, incident de sécurité.
    ///
    /// <para>Comme la suspension par client, elle n'est qu'une **donnée** ici : ce qui la rend
    /// effective est la garde d'écriture du serveur MCP, qui la relit à chaque appel. Un drapeau que
    /// personne ne fait respecter serait cosmétique et trompeur.</para>
    /// </summary>
    public async Task<bool> SetSuspendedAsync(Guid id, bool suspended, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE public.ff_esn SET is_suspended = @suspended WHERE esn_id = @id";
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("suspended", suspended);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// L'organisation propriétaire d'un environnement est-elle suspendue ? Lu par la garde
    /// d'écriture à chaque appel de tool. Renvoie <c>false</c> pour un environnement sans
    /// organisation : il n'y a alors rien à suspendre, et refuser serait une régression.
    /// </summary>
    public async Task<bool> IsEsnSuspendedForTenantAsync(string schema, CancellationToken cancellationToken = default)
    {
        TenantSchemaName.Validate(schema);
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT e.is_suspended FROM public.ff_esn e
            JOIN public.ff_tenant t ON t.esn_id = e.esn_id
            WHERE t.schema_name = @schema
            """;
        command.Parameters.AddWithValue("schema", schema);
        return await command.ExecuteScalarAsync(cancellationToken) is bool suspended && suspended;
    }

    /// <summary>
    /// Résout l'ESN depuis l'annuaire Entra du jeton. C'est la seule résolution autorisée pour
    /// une requête entrante : l'appelant ne choisit pas son ESN, son jeton la désigne.
    /// </summary>
    public Task<EsnInfo?> FindByEntraTenantAsync(string? entraTenantId, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(entraTenantId)
            ? Task.FromResult<EsnInfo?>(null)
            : QuerySingleAsync("WHERE entra_tenant_id = @value", entraTenantId, cancellationToken);

    public Task<EsnInfo?> FindByNameAsync(string name, CancellationToken cancellationToken = default) =>
        QuerySingleAsync("WHERE name = @value", name, cancellationToken);

    /// <summary>Résout une ESN par son ID public court (4 chiffres) — celui porté dans l'URL (F-1001).</summary>
    public async Task<EsnInfo?> FindByShortIdAsync(int shortId, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM public.ff_esn WHERE short_id = @sid";
        command.Parameters.AddWithValue("sid", shortId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<EsnInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM public.ff_esn ORDER BY name";

        var results = new List<EsnInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Read(reader));
        }

        return results;
    }

    /// <summary>
    /// Résout le schéma (env interne) depuis l'URL de connecteur <c>/mcp/{esnId}/{envCode}</c> :
    /// jointure ESN (ID court) → env (code, unique par ESN). <c>null</c> si l'ESN ou l'env n'existe
    /// pas — le middleware traduit alors en 404 (F-1003).
    /// </summary>
    public async Task<string?> FindSchemaByEsnShortIdAndEnvCodeAsync(
        int esnShortId, string envCode, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.schema_name FROM public.ff_tenant t
            JOIN public.ff_esn e ON e.esn_id = t.esn_id
            WHERE e.short_id = @sid AND t.env_code = @code
            """;
        command.Parameters.AddWithValue("sid", esnShortId);
        command.Parameters.AddWithValue("code", envCode);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>
    /// Routage de connecteur d'un env : (ID court de son ESN, code d'env) — de quoi bâtir l'URL
    /// <c>/mcp/{esnId}/{envCode}</c> côté console (F-1004). <c>null</c> si l'env n'est pas rattaché.
    /// </summary>
    public async Task<ConnectorRouting?> FindConnectorRoutingAsync(string schema, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT e.short_id, t.env_code FROM public.ff_tenant t
            JOIN public.ff_esn e ON e.esn_id = t.esn_id
            WHERE t.schema_name = @schema
            """;
        command.Parameters.AddWithValue("schema", schema);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0) || reader.IsDBNull(1))
        {
            return null;
        }

        return new ConnectorRouting(reader.GetInt32(0), reader.GetString(1));
    }

    /// <summary>
    /// Routage de **tous** les clients en une requête (schéma → connecteur). La liste des clients
    /// interrogeait l'annuaire client par client : autant d'allers-retours que de clients, pour une
    /// information qu'une seule jointure suffit à produire.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ConnectorRouting>> ListConnectorRoutingsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.schema_name, e.short_id, t.env_code FROM public.ff_tenant t
            JOIN public.ff_esn e ON e.esn_id = t.esn_id
            WHERE e.short_id IS NOT NULL AND t.env_code IS NOT NULL
            """;

        var routings = new Dictionary<string, ConnectorRouting>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            routings[reader.GetString(0)] = new ConnectorRouting(reader.GetInt32(1), reader.GetString(2));
        }

        return routings;
    }

    /// <summary>
    /// Fixe le code d'env (normalisé) et l'Org Id Dataverse d'un client (F-1002). L'unicité
    /// <c>(esn_id, env_code)</c> est garantie en base : un doublon dans la même ESN lève une
    /// violation que l'appelant traduit en 409.
    /// </summary>
    public async Task SetEnvMetadataAsync(
        string schema, string envCode, string? dataverseOrgId, CancellationToken cancellationToken = default)
    {
        TenantSchemaName.Validate(schema);
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE public.ff_tenant
            SET env_code = @code, dataverse_org_id = COALESCE(@org, dataverse_org_id)
            WHERE schema_name = @schema
            """;
        command.Parameters.AddWithValue("code", EnvCode.Normalize(envCode));
        command.Parameters.AddWithValue("org", (object?)dataverseOrgId ?? DBNull.Value);
        command.Parameters.AddWithValue("schema", schema);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // --- Rattachement identité → ESN (F-1005, cadrage console en annuaire unique) --------------

    /// <summary>Rattache une identité (oid / email) à une ESN, avec un libellé lisible optionnel.</summary>
    public async Task MapIdentityToEsnAsync(
        string identityId, Guid esnId, string? displayName = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityId);
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO public.ff_identity_esn (identity_id, esn_id, display_name)
            VALUES (@id, @esn, @name)
            ON CONFLICT (identity_id) DO UPDATE SET
                esn_id = EXCLUDED.esn_id,
                display_name = COALESCE(EXCLUDED.display_name, public.ff_identity_esn.display_name)
            """;
        command.Parameters.AddWithValue("id", identityId);
        command.Parameters.AddWithValue("esn", esnId);
        command.Parameters.AddWithValue("name", (object?)displayName ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>ESN d'une identité (console) — le pivot du cadrage en annuaire unique, ou <c>null</c>.</summary>
    public async Task<EsnInfo?> FindEsnByIdentityAsync(string? identityId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(identityId))
        {
            return null;
        }

        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {QualifiedColumns} FROM public.ff_esn e
            JOIN public.ff_identity_esn m ON m.esn_id = e.esn_id
            WHERE m.identity_id = @id
            """;
        command.Parameters.AddWithValue("id", identityId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task UnmapIdentityFromEsnAsync(string identityId, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM public.ff_identity_esn WHERE identity_id = @id";
        command.Parameters.AddWithValue("id", identityId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Identités rattachées à une ESN (admins/consultants) — pour l'écran d'accès.</summary>
    public async Task<IReadOnlyList<EsnIdentity>> ListEsnIdentitiesAsync(Guid esnId, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT identity_id, display_name, created_at_utc FROM public.ff_identity_esn WHERE esn_id = @esn ORDER BY created_at_utc";
        command.Parameters.AddWithValue("esn", esnId);

        var results = new List<EsnIdentity>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new EsnIdentity(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetDateTime(2)));
        }

        return results;
    }

    /// <summary>Rattache un client à son ESN.</summary>
    public async Task AttachTenantAsync(string schema, Guid esnId, CancellationToken cancellationToken = default)
    {
        TenantSchemaName.Validate(schema);
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE public.ff_tenant SET esn_id = @esn WHERE schema_name = @schema";
        command.Parameters.AddWithValue("esn", esnId);
        command.Parameters.AddWithValue("schema", schema);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Schémas des clients d'une ESN. C'est le cadrage des données : un administrateur d'ESN ne
    /// doit jamais voir les clients d'une autre.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListTenantSchemasAsync(Guid esnId, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT schema_name FROM public.ff_tenant WHERE esn_id = @esn ORDER BY schema_name";
        command.Parameters.AddWithValue("esn", esnId);

        var schemas = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            schemas.Add(reader.GetString(0));
        }

        return schemas;
    }

    /// <summary>
    /// ESN d'un client (schéma → <c>esn_id</c>), ou <c>null</c> s'il n'existe pas ou n'est rattaché
    /// à aucune ESN. Pivot de la garde d'accès par-tenant (F-604) : un appelant ne touche un client
    /// que si l'ESN du client est la sienne. Requête paramétrée : pas de validation de forme requise.
    /// </summary>
    public async Task<Guid?> FindEsnIdForTenantAsync(string schema, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT esn_id FROM public.ff_tenant WHERE schema_name = @schema";
        command.Parameters.AddWithValue("schema", schema);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
    }

    /// <summary>
    /// ESN **complète** d'un client (schéma → jointure <c>ff_tenant</c> → <c>ff_esn</c>), ou
    /// <c>null</c> si le client n'existe pas ou n'est rattaché à aucune ESN. Sert à résoudre au
    /// runtime les ressources par ESN (coffre, conteneur, base — F-605) depuis le tenant courant.
    /// </summary>
    public async Task<EsnInfo?> FindEsnForTenantAsync(string schema, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {QualifiedColumns} FROM public.ff_esn e
            JOIN public.ff_tenant t ON t.esn_id = e.esn_id
            WHERE t.schema_name = @schema
            """;
        command.Parameters.AddWithValue("schema", schema);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private async Task<EsnInfo?> QuerySingleAsync(string where, string value, CancellationToken cancellationToken)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM public.ff_esn {where}";
        command.Parameters.AddWithValue("value", value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static EsnInfo Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.GetDateTime(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? 0 : reader.GetInt32(8),
        !reader.IsDBNull(9) && reader.GetBoolean(9));
}
