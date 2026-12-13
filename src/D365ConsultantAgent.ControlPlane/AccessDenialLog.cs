using Npgsql;
using NpgsqlTypes;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>Un accès refusé au niveau authentification/autorisation (F-902).</summary>
public sealed record AccessDenial(
    long Id,
    DateTime OccurredAtUtc,
    int Status,
    string? Reason,
    string? Identity,
    string? AppId,
    string? EsnTenantId,
    string Path);

/// <summary>
/// Journal des **refus d'accès** au niveau auth (401/403), dans <c>public.ff_access_denied</c>.
///
/// Les refus de la **gate** d'écriture (I2, suspension) sont déjà tracés dans <c>ff_actionlog</c>
/// (par tenant) : ils ont un tenant, un run, un ticket. Les refus **d'authentification** n'en ont
/// pas — ils surviennent avant toute résolution de tenant — d'où une table **publique** dédiée, aux
/// côtés de <c>ff_esn</c>/<c>ff_tenant</c>. Les deux sources, corrélées par l'AdminApi, donnent la
/// vue complète « qui s'est vu refuser quoi » (F-902) sans coupler la console à un service externe.
/// </summary>
public sealed class AccessDenialLog
{
    private readonly string _connectionString;

    // Même garde-fou que l'annuaire : le schéma se vérifie une fois par processus, pas à chaque
    // écriture — ce journal est alimenté sur le chemin d'une requête refusée, il doit rester léger.
    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private volatile bool _ensured;

    public AccessDenialLog(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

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
            CREATE TABLE IF NOT EXISTS public.ff_access_denied (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                occurred_at_utc timestamptz NOT NULL DEFAULT now(),
                status int NOT NULL,
                reason text,
                identity text,
                app_id text,
                esn_tenant_id text,
                path text NOT NULL);

            CREATE INDEX IF NOT EXISTS ix_ff_access_denied_time ON public.ff_access_denied (occurred_at_utc);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RecordAsync(
        int status, string? reason, string? identity, string? appId, string? esnTenantId, string path,
        CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO public.ff_access_denied (status, reason, identity, app_id, esn_tenant_id, path)
            VALUES (@status, @reason, @identity, @app, @esn, @path)
            """;
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("reason", (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue("identity", (object?)identity ?? DBNull.Value);
        command.Parameters.AddWithValue("app", (object?)appId ?? DBNull.Value);
        command.Parameters.AddWithValue("esn", (object?)esnTenantId ?? DBNull.Value);
        command.Parameters.AddWithValue("path", path);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Refus depuis <paramref name="since"/>. <paramref name="esnTenantId"/> non nul cadre la vue à
    /// une ESN (un Esn.Admin ne voit que les refus de son annuaire) ; nul = tout (éditeur).
    /// </summary>
    public async Task<IReadOnlyList<AccessDenial>> ListAsync(
        DateTime since, string? esnTenantId, CancellationToken cancellationToken = default)
    {
        await EnsureAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, occurred_at_utc, status, reason, identity, app_id, esn_tenant_id, path
            FROM public.ff_access_denied
            WHERE occurred_at_utc >= @since AND (@esn IS NULL OR esn_tenant_id = @esn)
            ORDER BY occurred_at_utc DESC
            """;
        command.Parameters.AddWithValue("since", since);
        // Type explicite : un DBNull non typé casse l'inférence Npgsql sur `@esn IS NULL`.
        command.Parameters.Add(new NpgsqlParameter("esn", NpgsqlDbType.Text) { Value = (object?)esnTenantId ?? DBNull.Value });

        var results = new List<AccessDenial>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new AccessDenial(
                reader.GetInt64(0),
                reader.GetDateTime(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetString(7)));
        }

        return results;
    }
}
