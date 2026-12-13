using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace D365ConsultantAgent.ControlPlane.Repositories;

/// <summary>
/// Append-only store for <see cref="ActionLogEntry"/>. No update or delete is exposed here,
/// and <see cref="ControlPlaneDbContext"/> rejects any mutation of tracked entries at save time.
///
/// <para><see cref="ActionLogEntry.Actor"/> est estampillé ici depuis <see cref="ICallerContext"/> —
/// identité **ambiante**, jamais passée en paramètre, exactement comme pour les compteurs d'usage
/// (ADR-008 / O9). Le champ existait depuis la première migration mais n'était rempli qu'à un seul
/// endroit (<c>record_approval</c>) : le journal d'audit savait *quoi*, *quand* et *sur quel ticket*,
/// mais **pas *qui*** — et la console affichait une colonne « acteur » systématiquement vide.
/// Le confier aux sites d'appel aurait garanti qu'on l'oublie ; ils sont une trentaine.</para>
///
/// <para>C'est d'autant plus nécessaire que D365ConsultantAgent écrit dans le Dataverse du client sous une
/// **identité applicative unique** (décision du 27/07) : l'audit natif du client ne montre qu'un
/// compte technique, donc ce journal est la **seule** source capable de dire qui a agi.</para>
/// </summary>
public sealed class ActionLogStore : IActionLogStore
{
    private readonly ControlPlaneDbContext _db;
    private readonly ICallerContext _caller;

    public ActionLogStore(ControlPlaneDbContext db, ICallerContext? caller = null)
    {
        _db = db;
        _caller = caller ?? new AnonymousCallerContext();
    }

    public async Task<ActionLogEntry> AppendAsync(ActionLogEntry entry, CancellationToken cancellationToken = default)
    {
        // Un acteur déjà porté par l'entrée gagne : `record_approval` nomme la personne qui a
        // approuvé, qui n'est pas forcément celle qui exécute.
        entry.Actor ??= Describe(_caller);

        _db.ActionLog.Add(entry);
        await _db.SaveChangesAsync(cancellationToken);
        return entry;
    }

    /// <summary>
    /// Rend l'appelant lisible par un humain qui relit le journal six mois plus tard. Un appelant non
    /// authentifié laisse **null** plutôt qu'une valeur inventée : « non attribué » est une
    /// information, un faux acteur serait un mensonge.
    /// </summary>
    private static string? Describe(ICallerContext caller)
    {
        if (!string.IsNullOrWhiteSpace(caller.UserName))
        {
            return caller.UserId is { Length: > 0 } id ? $"{caller.UserName} ({id})" : caller.UserName;
        }

        if (!string.IsNullOrWhiteSpace(caller.UserId))
        {
            return caller.UserId;
        }

        // Jeton d'application (connecteur dédié) : aucune personne derrière l'appel. On nomme le
        // connecteur au lieu de laisser vide — c'est ce qui distingue « personne identifiée » de
        // « machine », et c'est une limite connue du connecteur à secret d'application.
        return string.IsNullOrWhiteSpace(caller.AppId) ? null : $"app:{caller.AppId}";
    }

    public async Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        return await _db.ActionLog.AsNoTracking()
            .Where(e => e.RunId == runId)
            .OrderBy(e => e.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<string?> LastWriteToolSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken = default)
    {
        // Seuls les SUCCES comptent : un refus n'a rien change dans l'environnement, et le compter
        // ferait declarer perime un index qui ne l'est pas.
        return await _db.ActionLog.AsNoTracking()
            .Where(e => e.OccurredAtUtc > sinceUtc && e.Outcome == ActionOutcome.Success)
            .Where(e => WriteToolNames.Contains(e.ToolName))
            .OrderByDescending(e => e.Id)
            .Select(e => e.ToolName)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Les tools dont l'effet se voit dans les metadonnees, donc dans l'index. Une publication ou
    /// une livraison ne changent pas la forme des composants et n'ont pas a perimer la connaissance.
    /// </summary>
    private static readonly string[] WriteToolNames =
    [
        "create_table", "create_column", "create_relationship", "create_optionset",
        "update_table", "update_column", "update_optionset",
        "create_view", "update_view_fetchxml", "patch_form",
        "upsert_webresource", "add_command_button", "update_command_button", "hide_command_button",
        "register_step", "disable_step", "remove_step", "upsert_plugin_assembly",
    ];
}
