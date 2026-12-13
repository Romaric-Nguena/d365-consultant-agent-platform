using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Command bar customization on modern commanding (F-503). Two rules are coded:
/// a JavaScript button must name both its web resource and its function (a half-configured
/// button silently does nothing at runtime), and a command that does not exist as a MODERN
/// command is refused with the reason — pre-existing classic commands must be migrated by the
/// platform first (Learn limitation, verified 19/07/2026). Buttons join the run's FIX.
/// </summary>
public sealed class CommandBarService : ICommandBarService
{
    /// <summary>Command bar locations exposed to the agent (appaction.location option set).</summary>
    private static readonly IReadOnlyDictionary<string, int> Locations = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["Form"] = 0,
        ["MainGrid"] = 1,
        ["SubGrid"] = 2,
        ["AssociatedGrid"] = 3,
        ["QuickForm"] = 4,
    };

    private readonly IRunLifecycleService _runs;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    public CommandBarService(
        IRunLifecycleService runs,
        IDataverseGateway dataverse,
        IActionLogStore journal,
        IUsageRecorder usage)
    {
        _runs = runs;
        _dataverse = dataverse;
        _journal = journal;
        _usage = usage;
    }

    public Task<IReadOnlyList<CommandButtonInfo>> ListButtonsAsync(
        string tableLogicalName, string? location = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableLogicalName);
        int? code = null;
        if (!string.IsNullOrWhiteSpace(location))
        {
            code = ResolveLocation(location);
        }

        return ListAsync(tableLogicalName.ToLowerInvariant(), code, cancellationToken);
    }

    public Task<CommandButtonResult> AddButtonAsync(
        Guid runId, AddCommandButtonInput input, CancellationToken cancellationToken = default) =>
        ExecuteAsync(runId, "add_command_button", async (run, fix, ct) =>
        {
            var table = input.TableLogicalName.ToLowerInvariant();
            var location = ResolveLocation(input.Location);

            // Half-configured JavaScript = a button that silently does nothing once clicked.
            var hasWebResource = !string.IsNullOrWhiteSpace(input.JavaScriptWebResource);
            var hasFunction = !string.IsNullOrWhiteSpace(input.JavaScriptFunction);
            if (hasWebResource != hasFunction)
            {
                throw new CommandBarException(
                    "A JavaScript button needs BOTH its web resource and its function name — "
                    + "omit both for a configuration-only button.");
            }

            // The platform requires the unique name to carry a valid customization prefix
            // (real-environment finding, 19/07/2026) — same discipline as every other
            // component name (I8): it comes from the publisher of the run's FIX.
            var publisher = await _dataverse.GetSolutionPublisherAsync(fix, ct);
            var prefix = publisher.Prefix.ToLowerInvariant();

            // #158 — le nom porte l'application, sans quoi le concepteur de commandes ne listera
            // jamais ce bouton et le client ne pourra le reprendre qu'avec nous.
            var app = input.UniqueName is null
                ? await ResolveAppAsync(table, input.AppUniqueName, ct)
                : null;
            var uniqueName = input.UniqueName
                ?? ModernCommandName.For(prefix, app!.AppId, app.UniqueName, table, input.Label, location);
            if (!uniqueName.StartsWith($"{prefix}_", StringComparison.OrdinalIgnoreCase))
            {
                throw new CommandBarException(
                    $"Command name '{uniqueName}' refused: it must start with the publisher prefix '{prefix}_' of the run's FIX.");
            }

            // Le doublon se cherche sous les DEUX formes. #158 a change le nom genere : sans cela,
            // un bouton ecrit avant aurait cesse d'etre reconnu, et on en aurait pose un second
            // portant le meme libelle sur la meme barre — deux « Submit » cote a cote, ce que
            // personne ne remarque avant de le voir en production.
            var legacyName = input.UniqueName is null
                ? ModernCommandName.Legacy(prefix, table, input.Label, location)
                : null;

            var onBar = await _dataverse.ListCommandsAsync(table, location, ct);
            var existing = onBar.FirstOrDefault(c =>
                c.UniqueName.Equals(uniqueName, StringComparison.OrdinalIgnoreCase)
                || (legacyName is not null && c.UniqueName.Equals(legacyName, StringComparison.OrdinalIgnoreCase)));

            // #176 — la migration d'un ancien bouton doit être possible SANS quitter le produit.
            //
            // Un bouton écrit avant #158 porte un nom court, donc le concepteur ne le listera jamais,
            // et un nom unique ne se renomme pas : le rendre éditable exige d'en créer un neuf. Or le
            // test de collision portait sur l'EXISTENCE : masquer l'ancien ne débloquait rien, alors
            // que le refus disait « hidden or deleted ». Mesuré le 27/08 par une session pair, qui a
            // masqué, réessayé, obtenu le même refus, puis remis en état. Sans tool de suppression,
            // la seule issue était le portail — ou renommer un bouton que les utilisateurs voient.
            //
            // On autorise donc le cas, et LUI SEUL : l'ancien nom, déjà masqué, remplacé par un nom
            // que le concepteur saura lire. Deux boutons visibles au même libellé restent refusés —
            // c'est la confusion que cette vérification existe pour empêcher.
            var migration = existing is not null
                && existing.Hidden
                && !ModernCommandName.IsDesignerVisible(existing.UniqueName)
                && ModernCommandName.IsDesignerVisible(uniqueName);

            if (existing is not null && !migration)
            {
                var vieuxNom = !ModernCommandName.IsDesignerVisible(existing.UniqueName)
                    ? " That one was written before 26/08/2026, so it carries the short name and the "
                      + "command designer cannot list it. A unique name is immutable, so making it "
                      + "editable by hand means creating a NEW command and retiring this one. "
                      + "HIDE IT FIRST (hide_command_button), then call this tool again with the same "
                      + "label: a hidden short-name command no longer blocks its replacement. Nothing "
                      + "deletes it — no tool removes a command from the environment — so it stays "
                      + "hidden until someone removes it in the maker portal, and it stays a component "
                      + "of its FIX solution."
                    : string.Empty;

                throw new CommandBarException(
                    $"A command named '{existing.UniqueName}' already exists on '{table}': "
                    + $"use update_command_button.{vieuxNom}");
            }

            var commandId = await _dataverse.CreateCommandAsync(new DataverseCommandSpec(
                uniqueName, input.Label, table, location,
                hasWebResource ? 2 : 0,
                input.JavaScriptWebResource, input.JavaScriptFunction, input.JavaScriptParameters,
                input.Tooltip, input.FontIcon, input.Sequence), fix, ct);

            await EnsureTableInFixAsync(fix, table, ct);
            return new CommandButtonResult(
                "add_command_button", fix, commandId, uniqueName, input.Label,
                input.Location, false, hasWebResource ? "JavaScript" : "None",
                migration ? existing!.UniqueName : null);
        }, cancellationToken);

    public Task<CommandButtonResult> UpdateButtonAsync(
        Guid runId, UpdateCommandButtonInput input, CancellationToken cancellationToken = default) =>
        ExecuteAsync(runId, "update_command_button", async (run, fix, ct) =>
        {
            var command = await ResolveModernCommandAsync(input.UniqueName, ct);
            if (!string.IsNullOrWhiteSpace(input.JavaScriptWebResource) != !string.IsNullOrWhiteSpace(input.JavaScriptFunction))
            {
                throw new CommandBarException(
                    "Changing the JavaScript action needs BOTH the web resource and the function name.");
            }

            await _dataverse.UpdateCommandAsync(command.Id, new DataverseCommandUpdate(
                input.Label, input.Tooltip, input.FontIcon, input.Sequence,
                Hidden: null, input.JavaScriptWebResource, input.JavaScriptFunction,
                input.JavaScriptParameters), fix, ct);

            await EnsureTableInFixAsync(fix, ExtractTable(command.UniqueName), ct);
            return new CommandButtonResult(
                "update_command_button", fix, command.Id, command.UniqueName,
                input.Label ?? command.Label ?? command.UniqueName,
                LocationName(command.Location), command.Hidden,
                input.JavaScriptFunction is null ? "unchanged" : "JavaScript");
        }, cancellationToken);

    public Task<CommandButtonResult> HideButtonAsync(
        Guid runId, string uniqueName, bool hidden = true, CancellationToken cancellationToken = default) =>
        ExecuteAsync(runId, "hide_command_button", async (run, fix, ct) =>
        {
            var command = await ResolveModernCommandAsync(uniqueName, ct);
            await _dataverse.UpdateCommandAsync(command.Id, new DataverseCommandUpdate(Hidden: hidden), fix, ct);

            await EnsureTableInFixAsync(fix, ExtractTable(command.UniqueName), ct);
            return new CommandButtonResult(
                hidden ? "hide_command_button" : "show_command_button", fix, command.Id,
                command.UniqueName, command.Label ?? command.UniqueName,
                LocationName(command.Location), hidden, "unchanged");
        }, cancellationToken);

    /// <summary>
    /// Finds a command among the MODERN ones. Absent means either a typo or — the common case —
    /// a classic command the platform has not migrated yet, which cannot be customized here.
    /// </summary>
    private async Task<DataverseCommandInfo> ResolveModernCommandAsync(string uniqueName, CancellationToken cancellationToken)
    {
        var table = ExtractTable(uniqueName);
        var commands = await ListRawAsync(table, null, cancellationToken);
        var command = commands.FirstOrDefault(c => c.UniqueName.Equals(uniqueName, StringComparison.OrdinalIgnoreCase))
            ?? throw new CommandBarException(
                $"No MODERN command named '{uniqueName}'"
                + (table is null ? string.Empty : $" on table '{table}'")
                + ". Either the name is wrong, or it is a classic command: the platform migrates "
                + "those to modern commanding incrementally, and until then they cannot be customized "
                + "this way (Microsoft limitation). Use list_command_buttons to see what is available.");

        if (command.IsManaged)
        {
            throw new CommandBarException(
                $"Command '{uniqueName}' is managed: customize it in an unmanaged layer first.");
        }

        return command;
    }

    /// <summary>
    /// Rattache a la FIX la table dont on modifie la barre de commandes.
    /// </summary>
    /// <remarks>
    /// Le composant qu'on touche n'est pas seulement la commande : c'est la <b>barre de commandes
    /// d'une table</b>. Sans la table dans la FIX, `publish_customizations` ne publie rien de cette
    /// table — et la modification n'atteint jamais le client.
    ///
    /// Constate le 29/07/2026 en jouant T4 : le bouton etait cree, correctement configure cote
    /// serveur, `check_missing_dependencies` repondait `exportReady: true` sans rien reclamer et le
    /// Solution Checker rendait `pass`. Le bouton restait pourtant inerte, parce que la FIX ne
    /// contenait aucune table (`publishedTables: []`). <b>Toute la chaine de controle etait au vert
    /// sur une livraison sans effet</b> — c'est ce silence qui rendait le defaut grave, plus que la
    /// panne elle-meme.
    ///
    /// Segmente (I4) : la table rejoint la solution sans ses sous-composants.
    /// </remarks>
    private async Task EnsureTableInFixAsync(string fix, string? tableLogicalName, CancellationToken cancellationToken)
    {
        // Nom unique hors convention (commande systeme) : on ne devine pas de table. L'operation se
        // poursuit — mais rien ne sera publie, ce que le resultat laisse voir.
        if (string.IsNullOrWhiteSpace(tableLogicalName))
        {
            return;
        }

        var metadataId = await _dataverse.GetTableMetadataIdAsync(tableLogicalName, cancellationToken);
        await _dataverse.AddSolutionComponentAsync(
            fix, ComponentTypeMap.ToCode("table"), metadataId,
            addRequiredComponents: false, doNotIncludeSubcomponents: true, cancellationToken);
    }

    /// <summary>Commands carry their table in the unique name (…!table!location) when generated.</summary>
    private static string? ExtractTable(string uniqueName)
    {
        var parts = uniqueName.Split('!');
        return parts.Length >= 2 && parts[1].Length > 0 ? parts[1].ToLowerInvariant() : null;
    }

    private async Task<IReadOnlyList<DataverseCommandInfo>> ListRawAsync(
        string? table, int? location, CancellationToken cancellationToken) =>
        table is null ? [] : await _dataverse.ListCommandsAsync(table, location, cancellationToken);

    private async Task<IReadOnlyList<CommandButtonInfo>> ListAsync(
        string table, int? location, CancellationToken cancellationToken) =>
        (await _dataverse.ListCommandsAsync(table, location, cancellationToken))
            .Select(c => new CommandButtonInfo(
                c.Id, c.UniqueName, c.Label, LocationName(c.Location), c.Hidden, c.IsManaged,
                c.JavaScriptWebResource, c.JavaScriptFunction, c.JavaScriptParameters, c.FontIcon,
                ModernCommandName.IsDesignerVisible(c.UniqueName)))
            .ToList();

    /// <summary>
    /// Trouve l'application dont la barre reçoit le bouton (#158). Nommée, on la vérifie. Muette, on
    /// la déduit — mais seulement quand une seule application expose la table : deviner reviendrait
    /// à poser un bouton dans une application que personne n'a choisie, et le nom est immuable.
    /// </summary>
    private async Task<DataverseAppSummary> ResolveAppAsync(
        string table, string? appUniqueName, CancellationToken cancellationToken)
    {
        var apps = await _dataverse.ListAppsAsync(false, cancellationToken);

        if (!string.IsNullOrWhiteSpace(appUniqueName))
        {
            return apps.FirstOrDefault(a => a.UniqueName.Equals(appUniqueName, StringComparison.OrdinalIgnoreCase))
                ?? throw new CommandBarException(
                    $"No unmanaged app named '{appUniqueName}' in this environment. "
                    + $"Available: {(apps.Count == 0 ? "none" : string.Join(", ", apps.Select(a => a.UniqueName)))}.");
        }

        var carrying = new List<DataverseAppSummary>();
        foreach (var app in apps)
        {
            var components = await _dataverse.ListAppComponentsAsync(app.AppId, cancellationToken);
            if (components.Any(c => string.Equals(c.Name, table, StringComparison.OrdinalIgnoreCase)))
            {
                carrying.Add(app);
            }
        }

        return carrying.Count switch
        {
            1 => carrying[0],
            0 => throw new CommandBarException(
                $"No unmanaged app exposes '{table}', so there is no command bar to put this button on. "
                + "Add the table to an app first (add_app_components), or name the app explicitly."),
            _ => throw new CommandBarException(
                $"{carrying.Count} apps expose '{table}': {string.Join(", ", carrying.Select(a => a.UniqueName))}. "
                + "The button belongs to ONE app's command bar and its name is immutable once written, "
                + "so this is a decision for the plan, not a guess — pass appUniqueName."),
        };
    }

    private static int ResolveLocation(string location) =>
        Locations.TryGetValue(location, out var code)
            ? code
            : throw new CommandBarException(
                $"Unknown location '{location}'. Supported: {string.Join(", ", Locations.Keys)}.");

    private static string LocationName(int code) =>
        Locations.FirstOrDefault(l => l.Value == code).Key ?? $"location_{code}";

    private async Task<CommandButtonResult> ExecuteAsync(
        Guid runId,
        string toolName,
        Func<Run, string, CancellationToken, Task<CommandButtonResult>> operation,
        CancellationToken cancellationToken)
    {
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);
        var fix = run.FixSolutionUniqueName
            ?? throw new InvalidOperationException($"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");

        try
        {
            var result = await operation(run, fix, cancellationToken);
            await JournalAsync(run, toolName, ActionOutcome.Success, result, cancellationToken);
            await RecordUsageAsync(run, toolName, "success", cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is CommandBarException or DataverseGatewayException or ArgumentException)
        {
            await JournalAsync(run, toolName, ActionOutcome.Refused, new { reason = ex.Message }, cancellationToken);
            await RecordUsageAsync(run, toolName, "refused", cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, toolName, ex);
            throw;
        }
    }

    private Task JournalAsync(Run run, string toolName, ActionOutcome outcome, object payload, CancellationToken cancellationToken) =>
        _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = toolName,
            Outcome = outcome,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);

    private Task RecordUsageAsync(Run run, string toolName, string outcome, CancellationToken cancellationToken) =>
        _usage.RecordAsync(UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
            $$"""{"tool":"{{toolName}}","outcome":"{{outcome}}"}""", cancellationToken);
}
