using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp;

/// <summary>
/// Central write gate (invariant I2), registered as a tools/call filter on every transport:
/// any tool declared as a write tool must carry a runId and the SHA-256 hash of the plan it
/// executes; the hash is verified in code against the persisted approvals before the tool runs.
/// Enforcement lives here — write tools contain no gate code and cannot forget it.
/// </summary>
public static class WriteToolGate
{
    /// <summary>
    /// Write tools shipped by D365ConsultantAgent (populated by LOT 1 items). Extra names can be added
    /// per host via the D365ConsultantAgent:WriteTools configuration array (used by tests).
    /// </summary>
    public static readonly IReadOnlyCollection<string> BuiltInWriteToolNames =
    [
        "create_fix_solution",
        "add_component_segmented",
        "remove_component",
        "create_table",
        "create_column",
        "create_relationship",
        "create_optionset",
        "update_table",
        "update_column",
        "update_optionset",
        "create_view",
        "update_view_fetchxml",
        "upsert_webresource",
        "publish_webresource",
        "export_solution",
        "capture_solution",
        "unpack_to_git",
        "publish_customizations",
        // L10a — applications model-driven. `validate_app` n'y est PAS : il lit, il n'ecrit rien,
        // et le mettre derriere la gate empecherait de constater ce qui manque avant d'avoir un plan.
        "create_model_driven_app",
        "add_app_components",
        "set_app_sitemap",
        "remove_app_components",
        "publish_app",
        // L8/#105 — flux. `list_flows` et `read_flow` n'y sont PAS : ils lisent. Seul le patch cible
        // ecrit, et il modifie un flux qui tourne peut-etre en production.
        "patch_flow_parameter",
        "run_solution_checker",
        "generate_delivery_report",
        "create_pull_request",
        "update_work_item",
        "create_work_item",
        "close_run_post_promotion",
        "patch_form",
        "create_plugin_branch",
        "scaffold_plugin",
        "commit_files",
        // ADR-022 — source d'app canvas. Elle atterrit dans le depot du client par l'integration Git,
        // et se patche donc par le meme chemin que le C# d'un plugin.
        "patch_canvas_source",
        "build_plugin",
        "run_unit_tests",
        "deploy_plugin",
        "upsert_plugin_assembly",
        "register_step",
        "disable_step",
        "remove_step",
        "add_command_button",
        "update_command_button",
        "hide_command_button",
    ];

    /// <summary>
    /// Tools that modify components: the first one of a run triggers the pre-intervention
    /// Git snapshot (cadrage §8.1) when a customizations repo is configured.
    /// </summary>
    public static readonly IReadOnlySet<string> ComponentWriteToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "add_component_segmented",
        "remove_component",
        "create_table",
        "create_column",
        "create_relationship",
        "create_optionset",
        "update_table",
        "update_column",
        "update_optionset",
        "create_view",
        "update_view_fetchxml",
        "upsert_webresource",
        "patch_form",
        "add_command_button",
        "update_command_button",
        "hide_command_button",
    };

    /// <summary>
    /// <b>Tracer n'est pas modifier</b> (#57). Un commentaire déposé sur un work item n'altère ni
    /// l'environnement du client ni son ticket : il dit ce qui s'est passé, à l'endroit où les
    /// humains regardent. Le changement d'état et le lien de pull request, eux, modifient le ticket
    /// et restent derrière la gate.
    ///
    /// <para><b>Pourquoi cette exception existe.</b> Le 30/07/2026, deux runs ont buté sur le même
    /// mur par des côtés opposés : un ticket d'<b>analyse</b>, dont le livrable EST un rapport, ne
    /// pouvait pas le publier faute de plan — un run qui n'écrit rien n'en a pas ; et un run
    /// <b>escaladé</b> pour injection ne laissait aucune trace sur le ticket, précisément dans le
    /// cas où il faut prévenir quelqu'un.</para>
    ///
    /// <para>L'alternative — faire signer un G1 pour publier un paragraphe — a été écartée : elle
    /// entraîne à signer sans lire, et c'est la seule chose qu'une gate ne peut pas se permettre.</para>
    ///
    /// <para><b>L'absence de <c>planHash</c> fait partie de la condition</b>, et pas par élégance :
    /// le tool substitue l'état de livraison de l'instance quand aucun n'est demandé. Sans cette
    /// clause, un appel « sans état » aurait donc changé l'état du ticket <i>via le défaut</i>, en
    /// ayant contourné la gate. Les deux côtés lisent maintenant la même règle : pas de hash ⇒
    /// commentaire seul.</para>
    /// </summary>
    private static bool IsTraceabilityOnly(string toolName, IDictionary<string, JsonElement>? arguments) =>
        toolName == "update_work_item"
        && GetStringArgument(arguments, "planHash") is null
        && GetStringArgument(arguments, "state") is null
        && GetStringArgument(arguments, "title") is null
        && !(arguments?.ContainsKey("pullRequestId") ?? false);

    /// <summary>Exposé pour les tests : la règle mérite d'être éprouvée cas par cas.</summary>
    public static bool IsTraceabilityOnlyForTests(string toolName, IDictionary<string, JsonElement>? arguments) =>
        IsTraceabilityOnly(toolName, arguments);

    public static McpRequestFilter<CallToolRequestParams, CallToolResult> CreateFilter(IReadOnlySet<string> writeToolNames)
    {
        return next => async (context, cancellationToken) =>
        {
            var toolName = context.Params?.Name;
            if (toolName is not null && writeToolNames.Contains(toolName))
            {
                await EnforceAsync(
                    context, toolName,
                    IsTraceabilityOnly(toolName, context.Params?.Arguments),
                    cancellationToken);
            }

            return await next(context, cancellationToken);
        };
    }

    private static async Task EnforceAsync(
        RequestContext<CallToolRequestParams> context,
        string toolName,
        bool traceabilityOnly,
        CancellationToken cancellationToken)
    {
        var runIdRaw = GetStringArgument(context.Params?.Arguments, "runId");
        var planHash = GetStringArgument(context.Params?.Arguments, "planHash");

        // Un commentaire seul (#57) n'exige pas de plan — mais il traverse quand même TOUT le
        // reste de cette garde. La suspension, en particulier : elle coupe l'accès d'un client,
        // et laisser filer des écritures « inoffensives » viderait la coupure de son sens.
        if (!traceabilityOnly
            && (runIdRaw is null || !Guid.TryParse(runIdRaw, out _) || string.IsNullOrWhiteSpace(planHash)))
        {
            throw new McpException(
                $"Write tool '{toolName}' refused: every write tool requires 'runId' (GUID) and 'planHash' " +
                "(SHA-256 of the approved plan) arguments (invariant I2).");
        }

        var services = context.Services
            ?? throw new McpException($"Write tool '{toolName}' refused: no request services available for approval verification.");

        // Suspension cuts every write tool instantly (F-401, cadrage §10.1) — checked before
        // anything else, in the central gate, so no tool can forget it.
        if (services.GetService(typeof(IClientProfileRepository)) is IClientProfileRepository profiles)
        {
            var profile = await profiles.GetAsync(cancellationToken);
            if (profile?.IsSuspended == true)
            {
                throw new McpException(
                    $"Write tool '{toolName}' refused: this tenant is SUSPENDED — every write tool is disabled until an administrator resumes it.");
            }

            // #82 : archive n'est pas suspendu. Le refus le dit, parce que le geste de reprise
            // n'est pas le meme — on ne « reprend » pas une mission finie, on la rouvre.
            if (profile?.ArchivedAtUtc is { } archiveLe)
            {
                throw new McpException(
                    $"Write tool '{toolName}' refused: this tenant was ARCHIVED on {archiveLe:yyyy-MM-dd} — "
                    + "its history stays readable, but it takes no more work. If this environment is alive again, "
                    + "un-archive it from the console; if you meant another client, check the connector path.");
            }
        }

        // Proposition #29 : suspension au niveau ORGANISATION. La vérification ci-dessus coupe UN
        // environnement ; celle-ci coupe tous ceux de l'organisation d'un seul geste (impayé, fin de
        // contrat, incident). Elle est faite ici, dans la garde centrale, pour la même raison que la
        // précédente : aucun tool ne peut l'oublier.
        if (services.GetService(typeof(D365ConsultantAgent.ControlPlane.EsnRegistry)) is D365ConsultantAgent.ControlPlane.EsnRegistry esns
            && services.GetService(typeof(ITenantContext)) is ITenantContext tenant
            && !string.IsNullOrWhiteSpace(tenant.TenantSchema)
            && await esns.IsEsnSuspendedForTenantAsync(tenant.TenantSchema, cancellationToken))
        {
            throw new McpException(
                $"Write tool '{toolName}' refused: the ORGANISATION owning this environment is SUSPENDED. "
                + "Every environment it owns is cut off until an administrator resumes it.");
        }

        if (traceabilityOnly)
        {
            return; // suspension vérifiée ci-dessus ; aucun plan à vérifier, aucun instantané à prendre
        }

        var runId = Guid.Parse(runIdRaw!);
        var approvals = (IApprovalService?)services.GetService(typeof(IApprovalService))
            ?? throw new McpException($"Write tool '{toolName}' refused: approval service unavailable.");

        try
        {
            // `planHash` non vide est garanti par le refus ci-dessus : on n'arrive ici qu'en dehors
            // du mode traçabilité seule, et ce chemin exige runId ET planHash.
            await approvals.EnsureWriteAllowedAsync(runId, planHash!, toolName, cancellationToken);
        }
        catch (ApprovalRequiredException ex)
        {
            throw new McpException(ex.Message);
        }

        // First component write of the run → pre-intervention Git snapshot (cadrage §8.1).
        if (ComponentWriteToolNames.Contains(toolName)
            && services.GetService(typeof(ISolutionSnapshotService)) is ISolutionSnapshotService snapshots)
        {
            try
            {
                await snapshots.EnsureBeforeSnapshotAsync(runId, cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                throw new McpException(
                    $"Write tool '{toolName}' refused: the pre-intervention snapshot failed — {ex.Message}");
            }
        }
    }

    private static string? GetStringArgument(IDictionary<string, JsonElement>? arguments, string name)
    {
        if (arguments is not null
            && arguments.TryGetValue(name, out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }
}
