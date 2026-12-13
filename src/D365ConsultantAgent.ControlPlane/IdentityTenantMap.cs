using Npgsql;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Rattachement d'une identité (utilisateur ou application) à ses tenants (F-701).
/// Vit dans le schéma <c>public</c>, aux côtés de <see cref="TenantRegistry"/> et
/// <see cref="EsnRegistry"/> : c'est ce qui permet à un appelant hébergé — qui ne peut pas
/// transmettre d'en-tête — d'atterrir sur SON tenant, donc SON environnement Dataverse, à partir
/// de la seule identité de son jeton.
///
/// <para><b>Une identité, PLUSIEURS environnements (#80, corrigé le 05/08/2026).</b> La clé
/// primaire portait auparavant sur <c>identity_id</c> seul, et l'écriture était un
/// <c>DO UPDATE</c> : rattacher un consultant à un second client le <b>détachait</b> du premier,
/// pendant que la console annonçait « ajout réussi ». Un consultant ne pouvait donc pas servir deux
/// clients — c'est-à-dire faire de la TMA. Et il ne l'aurait découvert qu'en voyant ses tools
/// refusés sur un client où il travaillait la veille, avec un message parlant d'un rattachement
/// absent, jamais d'un rattachement effacé.</para>
///
/// <para>Résolution volontairement <b>à repli</b> : une identité sans aucun rattachement retombe sur
/// le tenant par défaut (comportement d'avant F-701), ce qui garantit zéro régression pour les accès
/// existants.</para>
/// </summary>
public sealed record IdentityTenantLink(string IdentityId, string TenantSchema, DateTime CreatedAtUtc);

public sealed class IdentityTenantMap
{
    private readonly string _connectionString;

    public IdentityTenantMap(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    public async Task EnsureAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        // La bascule de clé simple vers clé composite est faite ici, et pas dans une migration EF :
        // cette table vit dans `public`, hors des schémas de tenant que gèrent les migrations.
        // Elle est idempotente et ne s'exécute que si la clé est encore mono-colonne — les lignes
        // existantes sont uniques par identité, donc rien ne peut entrer en conflit.
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS public.ff_identity_map (
                identity_id text NOT NULL,
                tenant_schema text NOT NULL,
                created_at_utc timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY (identity_id, tenant_schema));

            DO $$
            BEGIN
                IF EXISTS (
                    SELECT 1
                    FROM pg_constraint c
                    JOIN pg_class t ON t.oid = c.conrelid
                    JOIN pg_namespace n ON n.oid = t.relnamespace
                    WHERE n.nspname = 'public'
                      AND t.relname = 'ff_identity_map'
                      AND c.contype = 'p'
                      AND array_length(c.conkey, 1) = 1)
                THEN
                    ALTER TABLE public.ff_identity_map DROP CONSTRAINT ff_identity_map_pkey;
                    ALTER TABLE public.ff_identity_map
                        ADD CONSTRAINT ff_identity_map_pkey PRIMARY KEY (identity_id, tenant_schema);
                END IF;
            END $$;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Cette identité a-t-elle droit à <b>ce</b> tenant ?
    ///
    /// <para>C'est la question que pose le chemin d'URL, et la seule qui ait un sens quand une
    /// identité en sert plusieurs : « le chemin sélectionne, le rattachement autorise » (ADR-015).</para>
    /// </summary>
    public async Task<bool> IsAttachedAsync(string? identityId, string tenantSchema, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(identityId) || string.IsNullOrWhiteSpace(tenantSchema))
        {
            return false;
        }

        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT 1 FROM public.ff_identity_map WHERE identity_id = @id AND tenant_schema = @schema";
        command.Parameters.AddWithValue("id", identityId);
        command.Parameters.AddWithValue("schema", tenantSchema);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>Tous les tenants d'une identité, par ordre de rattachement.</summary>
    public async Task<IReadOnlyList<string>> ListTenantsAsync(string? identityId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(identityId))
        {
            return [];
        }

        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT tenant_schema FROM public.ff_identity_map WHERE identity_id = @id ORDER BY created_at_utc";
        command.Parameters.AddWithValue("id", identityId);

        var tenants = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tenants.Add(reader.GetString(0));
        }

        return tenants;
    }

    /// <summary>
    /// Le tenant d'une identité <b>quand il n'y en a qu'un</b>, sinon <c>null</c>.
    ///
    /// <para>Null couvre donc deux cas que l'appelant doit distinguer : aucun rattachement (repli
    /// sur le tenant par défaut, comportement historique) et <b>plusieurs</b> rattachements, où
    /// choisir à la place de l'appelant reviendrait à le servir sur un client au hasard. Utilisez
    /// <see cref="ListTenantsAsync"/> pour faire la différence.</para>
    /// </summary>
    public async Task<string?> ResolveTenantAsync(string? identityId, CancellationToken cancellationToken = default)
    {
        var tenants = await ListTenantsAsync(identityId, cancellationToken);
        return tenants.Count == 1 ? tenants[0] : null;
    }

    /// <summary>
    /// Rattache une identité à un tenant, <b>sans toucher à ses autres rattachements</b>.
    ///
    /// <para>Idempotent : rejouer l'ajout ne fait rien. C'est le <c>DO UPDATE</c> d'avant qui
    /// transformait un ajout en déplacement (#80).</para>
    /// </summary>
    public async Task MapAsync(string identityId, string tenantSchema, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityId);
        TenantSchemaName.Validate(tenantSchema);
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO public.ff_identity_map (identity_id, tenant_schema)
            VALUES (@id, @schema)
            ON CONFLICT (identity_id, tenant_schema) DO NOTHING
            """;
        command.Parameters.AddWithValue("id", identityId);
        command.Parameters.AddWithValue("schema", tenantSchema);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Détache une identité d'<b>un</b> tenant. Ses autres rattachements sont conservés.
    ///
    /// <para>Le tenant est obligatoire : retirer un accès depuis la fiche d'un client ne doit pas
    /// couper l'accès du consultant à ses autres clients — la symétrie du défaut #80.</para>
    /// </summary>
    public async Task UnmapAsync(string identityId, string tenantSchema, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityId);
        TenantSchemaName.Validate(tenantSchema);
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "DELETE FROM public.ff_identity_map WHERE identity_id = @id AND tenant_schema = @schema";
        command.Parameters.AddWithValue("id", identityId);
        command.Parameters.AddWithValue("schema", tenantSchema);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Identités rattachées à un tenant — pour la fiche client de la console.</summary>
    public async Task<IReadOnlyList<IdentityTenantLink>> ListForTenantAsync(string tenantSchema, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT identity_id, tenant_schema, created_at_utc FROM public.ff_identity_map WHERE tenant_schema = @schema ORDER BY created_at_utc";
        command.Parameters.AddWithValue("schema", tenantSchema);

        var links = new List<IdentityTenantLink>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            links.Add(new IdentityTenantLink(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2)));
        }

        return links;
    }
}
