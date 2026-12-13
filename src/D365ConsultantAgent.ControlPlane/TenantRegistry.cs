using Npgsql;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>A registered tenant (control-plane directory, F-401).</summary>
public sealed record TenantInfo(string Schema, string DisplayName, DateTime CreatedAtUtc);

/// <summary>
/// Directory of tenant schemas (public.ff_tenant — the only table living OUTSIDE tenant
/// schemas). Suspension stays on the per-tenant ClientProfile (authoritative, enforced by
/// the write gate); the registry only answers « which tenants exist? » for the AdminApi.
/// </summary>
public sealed class TenantRegistry
{
    private readonly string _connectionString;

    public TenantRegistry(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    // Même garde-fou que l'annuaire des ESN : le schéma ne bouge pas pendant la vie du processus, on
    // le vérifie UNE fois. Sans cela ce DDL repartait à chaque lecture — donc à chaque affichage de
    // la console, avec ouverture de connexion et pose de verrou sur une base Burstable à 1 cœur.
    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private volatile bool _ensured;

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
            CREATE TABLE IF NOT EXISTS public.ff_tenant (
                schema_name text PRIMARY KEY,
                display_name text NOT NULL,
                created_at_utc timestamptz NOT NULL DEFAULT now())
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> RegisterAsync(string schema, string displayName, CancellationToken cancellationToken = default)
    {
        TenantSchemaName.Validate(schema);
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO public.ff_tenant (schema_name, display_name)
            VALUES (@schema, @name)
            ON CONFLICT (schema_name) DO NOTHING
            """;
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("name", displayName);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<TenantInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT schema_name, display_name, created_at_utc FROM public.ff_tenant ORDER BY created_at_utc";
        var tenants = new List<TenantInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tenants.Add(new TenantInfo(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2).ToUniversalTime()));
        }

        return tenants;
    }

    /// <summary>
    /// État de suspension de **tous** les clients, en deux requêtes au lieu d'une par client.
    ///
    /// <para>La liste des clients de la console ouvrait un <c>DbContext</c> et une connexion par
    /// client juste pour lire ce booléen : avec dix clients, dix allers-retours sur une base
    /// Burstable à un seul cœur, chacun payant la latence réseau. Ici on demande d'abord quels
    /// schémas portent réellement la table (un client enregistré mais pas encore migré ferait échouer
    /// l'union), puis on lit le tout d'un coup.</para>
    ///
    /// <para>Les noms de schémas passent par <see cref="TenantSchemaName.Validate"/> avant d'être
    /// interpolés : un identifiant SQL ne peut pas être paramétré, la validation est donc ce qui
    /// tient lieu de garde-fou.</para>
    /// </summary>
    public async Task<IReadOnlyDictionary<string, bool>> GetSuspensionFlagsAsync(
        IEnumerable<string> schemas, CancellationToken cancellationToken = default)
    {
        var wanted = schemas.Distinct(StringComparer.Ordinal).ToList();
        foreach (var schema in wanted)
        {
            TenantSchemaName.Validate(schema);
        }

        var flags = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            return flags;
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        List<string> present = [];
        await using (var probe = connection.CreateCommand())
        {
            probe.CommandText = """
                SELECT table_schema FROM information_schema.tables
                WHERE table_name = 'ff_clientprofile' AND table_schema = ANY(@schemas)
                """;
            probe.Parameters.AddWithValue("schemas", wanted.ToArray());
            await using var reader = await probe.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                present.Add(reader.GetString(0));
            }
        }

        if (present.Count == 0)
        {
            return flags;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = string.Join(
            " UNION ALL ",
            present.Select(s =>
                $"""SELECT '{s}' AS schema_name, COALESCE(bool_or("IsSuspended"), false) AS suspended FROM "{s}".ff_clientprofile"""));

        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            flags[rows.GetString(0)] = rows.GetBoolean(1);
        }

        return flags;
    }

    /// <summary>
    /// Les dates d'<b>archivage</b> des clients demandes, en une seule requete (#82).
    ///
    /// <para>Meme raison que pour les suspensions : ouvrir un DbContext par client pour lire une
    /// date couterait un aller-retour par ligne affichee. La sonde porte ici sur la <b>colonne</b>
    /// et pas seulement sur la table — un schema cree avant la migration 0007 a bien son
    /// <c>ff_clientprofile</c>, sans <c>ArchivedAtUtc</c>, et l'interroger ferait echouer toute la
    /// liste pour un client en retard de migration.</para>
    /// </summary>
    public async Task<IReadOnlyDictionary<string, DateTime?>> GetArchiveDatesAsync(
        IEnumerable<string> schemas, CancellationToken cancellationToken = default)
    {
        var wanted = schemas.Distinct(StringComparer.Ordinal).ToList();
        foreach (var schema in wanted)
        {
            TenantSchemaName.Validate(schema);
        }

        var dates = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            return dates;
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        List<string> present = [];
        await using (var probe = connection.CreateCommand())
        {
            probe.CommandText = """
                SELECT table_schema FROM information_schema.columns
                WHERE table_name = 'ff_clientprofile' AND column_name = 'ArchivedAtUtc'
                  AND table_schema = ANY(@schemas)
                """;
            probe.Parameters.AddWithValue("schemas", wanted.ToArray());
            await using var reader = await probe.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                present.Add(reader.GetString(0));
            }
        }

        if (present.Count == 0)
        {
            return dates;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = string.Join(
            " UNION ALL ",
            present.Select(s =>
                $"""SELECT '{s}' AS schema_name, MAX("ArchivedAtUtc") AS archived FROM "{s}".ff_clientprofile"""));

        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            dates[rows.GetString(0)] = rows.IsDBNull(1) ? null : rows.GetDateTime(1);
        }

        return dates;
    }

    /// <summary>Un tenant existe-t-il dans l'annuaire ? (garde-fou du rattachement d'identité, F-701)</summary>
    public async Task<bool> ExistsAsync(string schema, CancellationToken cancellationToken = default)
    {
        TenantSchemaName.Validate(schema);
        await EnsureAsync(cancellationToken);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM public.ff_tenant WHERE schema_name = @schema";
        command.Parameters.AddWithValue("schema", schema);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }
}
