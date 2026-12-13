using System.ComponentModel;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>Résultat de la création d'une application model-driven.</summary>
public sealed record ModelDrivenAppResult(Guid AppId, string Name, string UniqueName, string Message);

/// <summary>Ce que la plateforme reproche à l'application, rendu tel quel.</summary>
public sealed record AppValidationResult(bool Valid, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);

/// <summary>
/// Applications model-driven (L10a) : création, composition, validation, publication.
///
/// <para><b>Pourquoi des tools sémantiques et pas du XML.</b> Une app model-driven <b>est</b> des
/// métadonnées Dataverse — <c>appmodule</c>, ses composants, son plan de site. L'invariant I1 tient
/// donc sans amendement : l'agent décrit ce qu'il veut (cette table, ce formulaire, cette vue), le
/// serveur construit et valide. Rien de ce qui part vers la plateforme n'est écrit par le modèle.</para>
///
/// <para><b>Ce que ces quatre tools ne font pas encore</b> : le <b>plan de site</b>. Sans lui,
/// <c>validate_app</c> répond « App does not contain Site Map » — c'est voulu et c'est honnête : le
/// tool dit ce qui manque au lieu de laisser croire l'app utilisable.</para>
/// </summary>
[McpServerToolType]
public sealed class ModelDrivenAppTools
{
    private readonly IDataverseGateway _dataverse;
    private readonly IRunLifecycleService _runs;
    private readonly IActionLogStore _journal;

    public ModelDrivenAppTools(
        IDataverseGateway dataverse,
        IRunLifecycleService runs,
        IActionLogStore journal)
    {
        _dataverse = dataverse;
        _runs = runs;
        _journal = journal;
    }

    [McpServerTool(Name = "create_model_driven_app")]
    [Description("Creates a model-driven app (appmodule) in the client's environment and adds it to the run's FIX solution — or RETURNS the existing one when an app already carries that unique name, so replaying a ticket or evolving a delivered app never produces two apps with the same business name. The UNIQUE name accepts ASCII letters and digits only, starting with a letter — Dataverse refuses anything else, and the publisher prefix is added by the platform, so do not write it. A refused name is reported BEFORE any write, with a suggestion, because a refusal after the plan was approved would invalidate that approval. The app is NOT usable until it has a site map and components: call validate_app to see what is missing. Requires an approved plan (runId + planHash).")]
    public async Task<ModelDrivenAppResult> CreateAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Display name of the app, as the business will read it (accents and spaces allowed).")] string name,
        [Description("UNIQUE name: ASCII letters and digits, starting with a letter (e.g. SuiviDossiers). Omit to derive it from the display name.")] string? uniqueName = null,
        [Description("What the app is for — goes into its description.")] string? description = null,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);

        var nomUnique = string.IsNullOrWhiteSpace(uniqueName)
            ? AppUniqueName.Suggest(name)
            : uniqueName!.Trim();

        // Le refus arrive AVANT l'écriture, et il porte une proposition : découvrir la règle sur un
        // rejet de la plateforme, après la gate G1, obligerait à refaire approuver le plan.
        if (AppUniqueName.Refusal(nomUnique) is { } motif)
        {
            var suggestion = AppUniqueName.Suggest(name);
            throw new McpException(
                motif + (suggestion is null ? string.Empty : $" Suggestion derived from the display name: '{suggestion}'."));
        }

        // L'app rejoint la FIX du run **à la création**, par le paramètre SolutionUniqueName : la
        // plateforme crée et rattache en une seule opération, et c'est elle qui détermine le type de
        // composant. Un AddSolutionComponent exigerait ici un code numérique — or la liste officielle
        // des componenttype ne contient AUCUNE entrée AppModule (vérifié le 16/08/2026). Le code
        // qu'on aurait écrit aurait été inventé, comme le 10355 des commandes l'avait été.
        var fix = run.FixSolutionUniqueName;
        if (string.IsNullOrWhiteSpace(fix))
        {
            throw new McpException(
                "This run has no FIX solution yet: call create_fix_solution first. "
                + "An app created outside a solution is owned by nobody — it would be neither "
                + "exported, nor delivered, nor traceable.");
        }

        // Reprendre une application EXISTANTE plutôt qu'en créer une seconde. Sans cela, rejouer un
        // ticket — ou faire évoluer une app déjà livrée — produirait deux applications portant le
        // même nom métier, dont une seule serait celle que le client utilise. Rien ne l'aurait dit.
        var existante = await _dataverse.FindAppByUniqueNameAsync(nomUnique!, cancellationToken);
        if (existante is { } dejaLa)
        {
            // Reprendre une application gérée serait annoncer « elle est reprise » alors que rien ne
            // pourra y être écrit. Le refus arrive donc ici, et non trois tools plus loin.
            await RefuserSiGereeAsync(run, dejaLa, "create_model_driven_app", cancellationToken);

            var reprise = new ModelDrivenAppResult(
                dejaLa, name, nomUnique!,
                $"App '{nomUnique}' already exists: it is reused as is, and no second app was "
                + "created. Add or remove its components, adjust its site map, then validate.");

            await JournalAsync(run, "create_model_driven_app", ActionOutcome.Success,
                new { appId = dejaLa, reprise = true }, cancellationToken);
            return reprise;
        }

        var appId = await _dataverse.CreateModelDrivenAppAsync(
            new DataverseAppSpec(name, nomUnique!, description), fix!, cancellationToken);

        var result = new ModelDrivenAppResult(
            appId, name, nomUnique!,
            $"App '{name}' created. It is not usable yet: add its components "
            + "(add_app_components) and its site map, then call validate_app.");

        await JournalAsync(run, "create_model_driven_app", ActionOutcome.Success, result, cancellationToken);
        return result;
    }

    [McpServerTool(Name = "add_app_components")]
    [Description("Adds components to a model-driven app: table, form, view, chart, dashboard, sitemap, businessprocessflow. Each component is designated by its type and its NAME — the logical name of a table, the name of a form, view or chart, with the owning table for the latter three. The server resolves the identifier; you never need a GUID, and an unknown name is refused by name. Pass an id only to lift an ambiguity. An unknown type is refused here, naming the accepted ones, rather than by a platform error that says nothing actionable. Requires an approved plan (runId + planHash).")]
    public async Task<string> AddComponentsAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Id (GUID) of the app, as returned by create_model_driven_app.")] string appId,
        [Description("Components to add: type (table, form, view, chart, dashboard, sitemap, businessprocessflow) and id.")] AppComponentInput[] components,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        if (!Guid.TryParse(appId, out var id))
        {
            throw new McpException($"'{appId}' is not a valid app id (GUID expected).");
        }

        await RefuserSiGereeAsync(run, id, "add_app_components", cancellationToken);

        var refs = await ResoudreComposantsAsync(components, cancellationToken);

        await _dataverse.AddAppComponentsAsync(id, refs, cancellationToken);

        // On rend CE QUI A ÉTÉ AJOUTÉ, avec l'identifiant que le serveur a résolu — pas un compte.
        // « 2 composant(s) ajouté(s) » cache ce qui est réellement parti vers la plateforme, et c'est
        // exactement ce qui a rendu #112 indiagnosticable : impossible de comparer ce qu'on envoie
        // avec ce que la plateforme range.
        var detail = string.Join(", ", refs.Select(r => $"{r.ComponentType} {r.ComponentId:D}"));
        await JournalAsync(run, "add_app_components", ActionOutcome.Success,
            new { appId = id, components = refs.Select(r => new { r.ComponentType, r.ComponentId }) }, cancellationToken);

        return $"{refs.Count} component(s) added to app {id}: {detail}. "
            + "These additions are DRAFT: they will appear neither in list_app_components nor to "
            + "users until publish_app has been called.";
    }

    [McpServerTool(Name = "remove_app_components")]
    [Description("Removes components from a model-driven app — the other half of updating one: a table that leaves the app, a view replaced by another. Removing a component does NOT delete it from the environment, it only takes it out of this app. Same designation as add_app_components: type and name. Requires an approved plan (runId + planHash).")]
    public async Task<string> RemoveComponentsAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Id (GUID) of the app.")] string appId,
        [Description("Components to remove: type and id.")] AppComponentInput[] components,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        if (!Guid.TryParse(appId, out var id))
        {
            throw new McpException($"'{appId}' is not a valid app id (GUID expected).");
        }

        await RefuserSiGereeAsync(run, id, "remove_app_components", cancellationToken);

        var refs = await ResoudreComposantsAsync(components, cancellationToken);

        await _dataverse.RemoveAppComponentsAsync(id, refs, cancellationToken);

        await JournalAsync(run, "remove_app_components", ActionOutcome.Success,
            new { appId = id, components = refs.Select(r => new { r.ComponentType, r.ComponentId }) }, cancellationToken);

        return $"{refs.Count} component(s) removed from app {id}. "
            + "They still exist in the environment: only their presence in this app changed. "
            + "This removal is DRAFT: list_app_components will keep showing them, and users will keep "
            + "seeing them, until publish_app has been called.";
    }

    [McpServerTool(Name = "set_app_sitemap")]
    [Description("Builds and attaches the app's SITE MAP from a semantic description: areas, each with groups, each with sub-areas pointing at a table (its default view opens) or at a URL. The server produces the XML and refuses what does not hold — a sub-area pointing at nothing or at two things, an area without a group, an identifier the schema rejects. You never write the XML: identifiers are derived from the titles and made unique, and titles go through the Titles/Title element with an LCID, the attribute form being deprecated. Called again on the same app, it REPLACES the existing site map instead of adding a second one — which is what updating an app's navigation means. Without a site map an app is not usable — this is what validate_app reports as 'App does not contain Site Map'. Requires an approved plan (runId + planHash).")]
    public async Task<string> SetSiteMapAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Id (GUID) of the app.")] string appId,
        [Description("Navigation areas, in display order. Each has groups, each group has sub-areas.")] SiteMapAreaInput[] areas,
        [Description("Locale id of the titles. 1036 = French (default), 1033 = English.")] int lcid = SiteMapBuilder.DefaultLcid,
        [Description("Set to true to replace a site map D365ConsultantAgent did not create. Refused by default: read it with get_app_sitemap first, and prefer add_app_sitemap_subarea to add navigation without rewriting the rest.")] bool replace = false,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        if (!Guid.TryParse(appId, out var id))
        {
            throw new McpException($"'{appId}' is not a valid app id (GUID expected).");
        }

        await RefuserSiGereeAsync(run, id, "set_app_sitemap", cancellationToken);

        var fix = run.FixSolutionUniqueName;
        if (string.IsNullOrWhiteSpace(fix))
        {
            throw new McpException("This run has no FIX solution: call create_fix_solution first.");
        }

        // Le XML est construit ICI, jamais reçu. C'est tout l'objet de l'invariant I1 : l'agent a
        // décrit une navigation, le serveur la traduit — et refuse ce qui ne tient pas, en nommant
        // l'élément fautif plutôt qu'en laissant la plateforme rendre un XML invalide.
        string xml;
        try
        {
            xml = SiteMapBuilder.Build(
                [.. (areas ?? []).Select(a => new SiteMapArea(
                    a.Title,
                    [.. (a.Groups ?? []).Select(g => new SiteMapGroup(
                        g.Title,
                        [.. (g.SubAreas ?? []).Select(sa => new SiteMapSubArea(sa.Title, sa.Entity, sa.Url, sa.Id))],
                        g.Id))],
                    a.Id))],
                lcid);
        }
        catch (SiteMapException ex)
        {
            throw new McpException(ex.Message);
        }

        // Le nom unique du plan de site suit celui de l'app : deux plans homonymes dans un même
        // environnement seraient refusés par la plateforme, et le lien avec son app serait perdu.
        var nomParDefaut = $"sitemap_{id:N}";

        // #124 : on refuse d'écraser une navigation qu'on n'a pas écrite. `UpsertAppSiteMapAsync`
        // retrouve le plan précédent par NOTRE nom déterministe — un plan fait dans le maker portal
        // en porte un autre, resterait invisible, et l'app se retrouverait avec DEUX plans de site.
        // Le consultant doit donc l'avoir lu avant de le remplacer.
        await RefuserSiPlanEtranger(run, id, nomParDefaut, replace, cancellationToken);

        // #136 — et c'est ici que `replace: true` mentait. Il levait le garde-fou sans changer le
        // MÉCANISME : le nom déterministe ne retrouvant pas un plan étranger, l'upsert en créait un
        // SECOND, et Dataverse refusait — « App can't have multiple site maps ». Le drapeau
        // promettait donc ce que l'implémentation ne pouvait pas tenir.
        //
        // On réécrit le plan EXISTANT, sous son propre nom unique : c'est exactement ce que fait
        // déjà `add_app_sitemap_subarea`, et c'est pourquoi lui fonctionnait.
        var existants = await _dataverse.GetAppSiteMapsAsync(id, cancellationToken);
        var nomUnique = existants.Count == 1 && !string.IsNullOrWhiteSpace(existants[0].UniqueName)
            ? existants[0].UniqueName!
            : nomParDefaut;

        var upsert = await _dataverse.UpsertAppSiteMapAsync(id, xml, nomUnique, fix!, cancellationToken);

        var zones = areas?.Length ?? 0;
        var sousZones = areas?.SelectMany(a => a.Groups ?? []).SelectMany(g => g.SubAreas ?? []).Count() ?? 0;
        await JournalAsync(run, "set_app_sitemap", ActionOutcome.Success,
            new { appId = id, siteMapId = upsert.SiteMapId, upsert.Created, zones, sousZones }, cancellationToken);

        // « Créé » sur une mise à jour laisserait croire qu'un second plan a été ajouté — et c'est
        // précisément la question qu'on se pose en faisant évoluer une application.
        return (upsert.Created
                ? $"Site map created ({zones} area(s), {sousZones} sub-area(s))"
                : $"Site map UPDATED ({zones} area(s), {sousZones} sub-area(s)) — the previous one was replaced, "
                    + "no second site map was added")
            + $", and attached to app {id}. "
            + "Call validate_app to confirm nothing is missing, then publish_app.";
    }

    [McpServerTool(Name = "get_app_sitemap")]
    [Description("Reads the SITE MAP of a model-driven app: its areas, groups and sub-areas, as they currently stand. Read-only. Call it BEFORE set_app_sitemap — that tool replaces the whole site map, so writing without reading destroys navigation you never saw. If it returns a site map D365ConsultantAgent did not create, prefer add_app_sitemap_subarea, which inserts one entry and leaves the rest untouched. An app with no site map is not usable: that is what validate_app reports as 'App does not contain Site Map'.")]
    public async Task<AppSiteMapView> GetSiteMapAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Id (GUID) of the app.")] string appId,
        CancellationToken cancellationToken = default)
    {
        await ResolveAsync(runId, cancellationToken);
        if (!Guid.TryParse(appId, out var id))
        {
            throw new McpException($"'{appId}' is not a valid app id (GUID expected).");
        }

        var plans = await _dataverse.GetAppSiteMapsAsync(id, cancellationToken);
        if (plans.Count == 0)
        {
            return new AppSiteMapView(
                id, null, null, [],
                "This app has no site map: nothing is browsable from it. set_app_sitemap creates one.");
        }

        // Plusieurs plans sur une même app est un état cassé, pas un cas nominal : le dire plutôt
        // que rendre le premier et laisser croire qu'il fait autorité.
        var avertissement = plans.Count > 1
            ? $"This app carries {plans.Count} site maps, which is a broken state: the platform "
                + "applies one of them and nothing says which. Have an administrator remove the "
                + "extra ones before writing."
            : null;

        var plan = plans[0];
        var nous = plan.UniqueName == $"sitemap_{id:N}";

        IReadOnlyList<SiteMapArea> zones;
        try
        {
            zones = SiteMapBuilder.Parse(plan.Xml);
        }
        catch (SiteMapException ex)
        {
            throw new McpException(
                $"The site map of app {id} could not be read: {ex.Message} "
                + "Do NOT call set_app_sitemap: it would replace a navigation nobody has been able "
                + "to look at.");
        }

        return new AppSiteMapView(
            id,
            plan.SiteMapId,
            plan.UniqueName,
            [.. zones.Select(z => new SiteMapAreaInput(
                z.Title,
                [.. z.Groups.Select(g => new SiteMapGroupInput(
                    g.Title,
                    [.. g.SubAreas.Select(sa => new SiteMapSubAreaInput(sa.Title, sa.Entity, sa.Url, sa.Id))],
                    g.Id))],
                z.Id))],
            avertissement ?? (nous
                ? null
                : "This site map was NOT created by D365ConsultantAgent: set_app_sitemap would replace it "
                    + "whole, and would leave the app carrying two site maps. Use "
                    + "add_app_sitemap_subarea to add an entry without touching the rest."));
    }

    [McpServerTool(Name = "add_app_sitemap_subarea")]
    [Description("Adds ONE navigation entry to an app's site map: a sub-area pointing at a table, in the area and group you name. Reads the current site map, inserts the entry, writes the whole back — so nothing else changes. This is the tool to use on a site map D365ConsultantAgent did not create; set_app_sitemap replaces everything and is refused on a foreign site map unless you pass replace. The area and group are created when they do not exist yet. Requires an approved plan (runId + planHash).")]
    public async Task<string> AddSiteMapSubAreaAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Id (GUID) of the app.")] string appId,
        [Description("Title of the area to add into. Created if absent.")] string areaTitle,
        [Description("Title of the group to add into. Created if absent.")] string groupTitle,
        [Description("Title of the navigation entry, as users will read it.")] string subAreaTitle,
        [Description("Logical name of the table the entry opens (its default view).")] string entity,
        [Description("Locale id of the titles. 1036 = French (default), 1033 = English.")] int lcid = SiteMapBuilder.DefaultLcid,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        if (!Guid.TryParse(appId, out var id))
        {
            throw new McpException($"'{appId}' is not a valid app id (GUID expected).");
        }

        await RefuserSiGereeAsync(run, id, "add_app_sitemap_subarea", cancellationToken);

        var fix = run.FixSolutionUniqueName;
        if (string.IsNullOrWhiteSpace(fix))
        {
            throw new McpException("This run has no FIX solution: call create_fix_solution first.");
        }

        var plans = await _dataverse.GetAppSiteMapsAsync(id, cancellationToken);
        if (plans.Count > 1)
        {
            throw new McpException(
                $"App {id} carries {plans.Count} site maps: the platform applies one of them and "
                + "nothing says which. Adding an entry could land on the one users never see. Have "
                + "an administrator remove the extra ones first.");
        }

        // Pas de plan du tout : on en crée un, ce qui reste additif — il n'y a rien à préserver.
        IReadOnlyList<SiteMapArea> zones = [];
        if (plans.Count == 1)
        {
            try
            {
                zones = SiteMapBuilder.Parse(plans[0].Xml);
            }
            catch (SiteMapException ex)
            {
                throw new McpException(
                    $"The current site map could not be read ({ex.Message}), so it cannot be added "
                    + "to without losing it. Nothing was written.");
            }
        }

        var (fusionnees, zoneCreee, groupeCree, deja) = InsererSousZone(
            zones, areaTitle, groupTitle, subAreaTitle, entity);

        if (deja)
        {
            // Idempotence : une entrée qui pointe déjà sur cette table n'est pas dupliquée. Deux
            // lignes de menu identiques seraient un défaut visible par tous les utilisateurs.
            return $"'{subAreaTitle}' already points at {entity} in group '{groupTitle}' of area "
                + $"'{areaTitle}': the site map was left untouched.";
        }

        string xml;
        try
        {
            xml = SiteMapBuilder.Build(fusionnees, lcid);
        }
        catch (SiteMapException ex)
        {
            throw new McpException(ex.Message);
        }

        var nomUnique = plans.Count == 1 ? plans[0].UniqueName ?? $"sitemap_{id:N}" : $"sitemap_{id:N}";
        var upsert = await _dataverse.UpsertAppSiteMapAsync(id, xml, nomUnique, fix!, cancellationToken);

        await JournalAsync(run, "add_app_sitemap_subarea", ActionOutcome.Success,
            new { appId = id, siteMapId = upsert.SiteMapId, areaTitle, groupTitle, subAreaTitle, entity },
            cancellationToken);

        var cree = (zoneCreee ? " Area created." : string.Empty) + (groupeCree ? " Group created." : string.Empty);
        return $"'{subAreaTitle}' now opens {entity} in group '{groupTitle}' of area '{areaTitle}'.{cree} "
            + "Everything else in the site map was preserved. "
            + "Call validate_app, then publish_app for users to see it.";
    }

    /// <summary>
    /// Insère la sous-zone dans une copie de la navigation, en créant zone et groupe au besoin.
    /// Rend aussi ce qui a été créé — le consultant doit savoir s'il vient d'ajouter une entrée ou
    /// une section entière.
    /// </summary>
    private static (IReadOnlyList<SiteMapArea> Areas, bool AreaCreated, bool GroupCreated, bool AlreadyThere)
        InsererSousZone(
            IReadOnlyList<SiteMapArea> zones, string areaTitle, string groupTitle,
            string subAreaTitle, string entity)
    {
        var table = entity?.Trim().ToLowerInvariant() ?? string.Empty;
        if (table.Length == 0)
        {
            throw new McpException("The entry points at no table: give the logical name of the table to open.");
        }

        var resultat = new List<SiteMapArea>(zones);
        var iZone = resultat.FindIndex(z => string.Equals(z.Title, areaTitle, StringComparison.OrdinalIgnoreCase));
        var zoneCreee = iZone < 0;
        var zone = zoneCreee ? new SiteMapArea(areaTitle, []) : resultat[iZone];

        var groupes = new List<SiteMapGroup>(zone.Groups);
        var iGroupe = groupes.FindIndex(g => string.Equals(g.Title, groupTitle, StringComparison.OrdinalIgnoreCase));
        var groupeCree = iGroupe < 0;
        var groupe = groupeCree ? new SiteMapGroup(groupTitle, []) : groupes[iGroupe];

        if (groupe.SubAreas.Any(sa => string.Equals(sa.Entity, table, StringComparison.OrdinalIgnoreCase)))
        {
            return (zones, false, false, true);
        }

        var sousZones = new List<SiteMapSubArea>(groupe.SubAreas)
        {
            new(subAreaTitle, table),
        };

        groupe = groupe with { SubAreas = sousZones };
        if (groupeCree) { groupes.Add(groupe); } else { groupes[iGroupe] = groupe; }

        zone = zone with { Groups = groupes };
        if (zoneCreee) { resultat.Add(zone); } else { resultat[iZone] = zone; }

        return (resultat, zoneCreee, groupeCree, false);
    }

    /// <summary>
    /// Refuse de remplacer un plan de site que D365ConsultantAgent n'a pas écrit (#124). L'upsert retrouve le
    /// précédent par <b>notre</b> nom déterministe : un plan fait ailleurs resterait invisible, et
    /// l'application se retrouverait avec deux plans de site sans qu'aucune erreur ne le dise.
    /// </summary>
    private async Task RefuserSiPlanEtranger(
        Run run, Guid appId, string nomUnique, bool replace, CancellationToken cancellationToken)
    {
        var plans = await _dataverse.GetAppSiteMapsAsync(appId, cancellationToken);
        var etranger = plans.FirstOrDefault(p => p.UniqueName != nomUnique);
        if (etranger is null || replace)
        {
            return;
        }

        var motif =
            $"App {appId} already carries a site map that D365ConsultantAgent did not create "
            + $"('{etranger.UniqueName}'). set_app_sitemap REPLACES the whole navigation, and here "
            + "it would leave the app with two site maps — the platform would apply one of them "
            + "and nothing would say which. Read it with get_app_sitemap, then either add your "
            + "entry with add_app_sitemap_subarea (which preserves the rest) or pass replace=true "
            + "to deliberately rewrite the whole navigation.";

        await JournalAsync(run, "set_app_sitemap", ActionOutcome.Refused,
            new { appId, reason = motif, foreignSiteMap = etranger.UniqueName }, cancellationToken);

        throw new McpException(motif);
    }

    [McpServerTool(Name = "list_apps")]
    [Description("Lists the model-driven apps of the environment: id, display name, unique name, and whether the app is managed. Read-only. Call it before touching an existing app — you cannot update what you cannot find, and guessing a unique name would CREATE another app instead of reaching the one you meant. Managed apps (shipped by Microsoft or an ISV) are excluded by default: they are readable, never modified.")]
    public async Task<IReadOnlyList<AppSummaryView>> ListAppsAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Include managed apps (Microsoft/ISV). Off by default.")] bool includeManaged = false,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        var apps = await _dataverse.ListAppsAsync(includeManaged, cancellationToken);
        var vue = apps.Select(a => new AppSummaryView(a.AppId, a.Name, a.UniqueName, a.IsManaged)).ToList();

        await JournalAsync(run, "list_apps", ActionOutcome.Success,
            new { count = vue.Count, includeManaged }, cancellationToken);

        return vue;
    }

    [McpServerTool(Name = "list_app_components")]
    [Description("Lists what the app contains AS PUBLISHED: its tables, forms, views, charts, business process flows and its site map, each with its logical name. Read-only. IMPORTANT: additions and removals do NOT appear here until publish_app is called — Dataverse keeps the pending changes in a draft and only stamps this list at publication. So a listing that looks unchanged after add_app_components means 'not published yet', not 'the write failed'. Call it before changing an existing app — updating what you cannot look at is working blind — and again after publish_app to confirm what the users actually get.")]
    public async Task<IReadOnlyList<AppComponentView>> ListComponentsAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Id (GUID) of the app.")] string appId,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        if (!Guid.TryParse(appId, out var id))
        {
            throw new McpException($"'{appId}' is not a valid app id (GUID expected).");
        }

        var composants = await _dataverse.ListAppComponentsAsync(id, cancellationToken);
        var vue = composants
            .Select(c => new AppComponentView(c.ComponentType, c.ComponentId, c.Name))
            .ToList();

        await JournalAsync(run, "list_app_components", ActionOutcome.Success,
            new { appId = id, count = vue.Count }, cancellationToken);

        return vue;
    }

    [McpServerTool(Name = "validate_app")]
    [Description("Asks the platform whether the app actually works: missing site map, table without form or view, broken dependency. Read-only. This is the only check that answers 'is this app usable?', and it is better asked before the user asks it. Errors block, warnings do not — both are returned as the platform words them.")]
    public async Task<AppValidationResult> ValidateAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Id (GUID) of the app.")] string appId,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        if (!Guid.TryParse(appId, out var id))
        {
            throw new McpException($"'{appId}' is not a valid app id (GUID expected).");
        }

        var validation = await _dataverse.ValidateAppAsync(id, cancellationToken);
        var result = new AppValidationResult(
            validation.Success,
            [.. validation.Issues.Where(i => i.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase)).Select(i => i.Message)],
            [.. validation.Issues.Where(i => !i.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase)).Select(i => i.Message)]);

        await JournalAsync(run, "validate_app", ActionOutcome.Success, result, cancellationToken);
        return result;
    }

    [McpServerTool(Name = "publish_app")]
    [Description("Publishes the model-driven app so users can see it. Refuses when the app does not pass validation — publishing an app the platform reports as broken puts the failure in front of the end user instead of the consultant. Requires an approved plan (runId + planHash).")]
    public async Task<string> PublishAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Id (GUID) of the app.")] string appId,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        if (!Guid.TryParse(appId, out var id))
        {
            throw new McpException($"'{appId}' is not a valid app id (GUID expected).");
        }

        await RefuserSiGereeAsync(run, id, "publish_app", cancellationToken);

        // On ne publie pas une application que la plateforme déclare cassée. Le refus est ici, en
        // code, et non dans une consigne : c'est la même règle que la gate d'écriture — ce qui
        // protège l'utilisateur final ne se délègue pas à la bonne volonté de l'agent.
        var validation = await _dataverse.ValidateAppAsync(id, cancellationToken);
        var erreurs = validation.Issues
            .Where(i => i.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase))
            .Select(i => i.Message)
            .ToList();

        if (erreurs.Count > 0)
        {
            await JournalAsync(run, "publish_app", ActionOutcome.Refused, new { appId = id, erreurs }, cancellationToken);
            throw new McpException(
                $"Publish refused: the platform reports {erreurs.Count} error(s) on this app — "
                + string.Join(" ; ", erreurs)
                + ". Fix them then call publish_app again; publishing now would put the failure in front of the end user.");
        }

        await _dataverse.PublishAppAsync(id, cancellationToken);
        await JournalAsync(run, "publish_app", ActionOutcome.Success, new { appId = id }, cancellationToken);
        return $"App {id} published.";
    }

    /// <summary>
    /// Refuse d'écrire dans une application <b>gérée</b> — et refuse aussi quand on ne sait pas.
    ///
    /// <para><b>La règle</b> (donneur d'ordre, 18/08/2026) : modifier une application Microsoft, ou
    /// déployée par une mise à jour Microsoft, est proscrit. Seules les applications <b>non gérées</b>
    /// sont modifiables : celles du client, ou celles qu'une ESN a déployées dans le cadre d'un projet
    /// ou d'une TMA.</para>
    ///
    /// <para><b>Pourquoi le refus est ici, en code.</b> Une application gérée n'est pas seulement
    /// « déconseillée » à modifier : la personnalisation serait écrasée à la prochaine mise à jour de
    /// l'éditeur, sans prévenir, et le client découvrirait la régression en production. Une consigne
    /// dans une description de tool ne protège de rien — c'est la même logique que la gate d'écriture.</para>
    ///
    /// <para><b>Pourquoi « je ne sais pas » refuse aussi.</b> La plateforme ne répond pas, ou
    /// l'application n'existe pas : dans les deux cas on ignore si elle est gérée. Traiter l'ignorance
    /// comme une autorisation reviendrait à ne poser la question que quand la réponse arrange.</para>
    /// </summary>
    private async Task RefuserSiGereeAsync(Run run, Guid appId, string tool, CancellationToken cancellationToken)
    {
        var geree = await _dataverse.IsAppManagedAsync(appId, cancellationToken);
        if (geree is false)
        {
            return;
        }

        var motif = geree is true
            ? $"App {appId} is MANAGED: it comes from Microsoft or a third-party publisher. "
                + "Modifying it is forbidden — the customisation would be overwritten by the "
                + "publisher's next update, in production, without warning. Only unmanaged apps can "
                + "be modified: the client's own, or those a service provider deployed as part of a "
                + "project or a maintenance contract. Create your own app (create_model_driven_app) "
                + "rather than touching this one."
            : $"Cannot tell whether app {appId} is managed: it does not exist in this environment, "
                + "or the platform did not answer. The write is refused — modifying a Microsoft app "
                + "is forbidden, and not knowing is not permission. "
                + "Check the id with list_apps, then call this tool again.";

        await JournalAsync(run, tool, ActionOutcome.Refused,
            new { appId, managed = geree, motif = "application gérée ou inconnue" }, cancellationToken);

        throw new McpException(motif);
    }

    /// <summary>
    /// Traduit les composants demandés en identifiants. Le nom d'abord, l'identifiant en
    /// échappatoire — et un refus <b>nommé</b> quand le composant n'existe pas, plutôt qu'un appel
    /// à la plateforme sur un identifiant vide.
    /// </summary>
    private async Task<List<DataverseComponentRef>> ResoudreComposantsAsync(
        AppComponentInput[]? components, CancellationToken cancellationToken)
    {
        if (components is null || components.Length == 0)
        {
            throw new McpException("No component given: pass at least a type and a name.");
        }

        var refs = new List<DataverseComponentRef>();
        foreach (var composant in components)
        {
            if (!string.IsNullOrWhiteSpace(composant.Id))
            {
                if (!Guid.TryParse(composant.Id, out var fourni))
                {
                    throw new McpException(
                        $"'{composant.Id}' is not a valid id for the '{composant.Type}' component.");
                }

                refs.Add(new DataverseComponentRef(composant.Type, fourni));
                continue;
            }

            if (string.IsNullOrWhiteSpace(composant.Name))
            {
                throw new McpException(
                    $"The '{composant.Type}' component has neither a name nor an id: give its name.");
            }

            var resolu = await _dataverse.ResolveAppComponentIdAsync(
                composant.Type, composant.Name!, composant.Table, cancellationToken);

            if (resolu is null)
            {
                throw new McpException(
                    $"No '{composant.Type}' component named '{composant.Name}' in this environment"
                    + (string.IsNullOrWhiteSpace(composant.Table) ? string.Empty : $" on table {composant.Table}")
                    + ". Check the name, or pass its id.");
            }

            refs.Add(new DataverseComponentRef(composant.Type, resolu.Value));
        }

        return refs;
    }

    private async Task<Run> ResolveAsync(string runId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        return await _runs.GetAsync(id, cancellationToken)
            ?? throw new McpException($"Run '{runId}' does not exist in the current tenant.");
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
}

/// <summary>
/// Un composant d'application : son type, et <b>son nom</b> — l'identifiant est résolu par le
/// serveur.
/// </summary>
/// <param name="Name">
/// Nom logique d'une table, ou nom d'un formulaire, d'une vue, d'un graphique. C'est ce que l'humain
/// connaît ; deviner un GUID est exactement ce qu'on ne veut pas d'un agent.
/// </param>
/// <param name="Table">
/// Table propriétaire, requise pour un formulaire, une vue ou un graphique : deux tables ont souvent
/// une vue « Actives ».
/// </param>
/// <param name="Id">
/// Échappatoire : l'identifiant, quand le nom est ambigu ou que le type n'est pas résoluble.
/// </param>
public sealed record AppComponentInput(string Type, string? Name = null, string? Table = null, string? Id = null);

/// <summary>
/// Une zone de navigation : le premier niveau du plan de site.
///
/// <para>Le titre peut être <b>absent</b> sur un élément relu d'un plan existant (#135) : un élément
/// sans titre affiche le nom de la table qu'il ouvre, et lui en inventer un remplacerait ce libellé
/// automatique par du texte figé. Pour un élément que vous CRÉEZ, donnez-en un.</para>
/// </summary>
public sealed record SiteMapAreaInput(string? Title, SiteMapGroupInput[] Groups, string? Id = null);

/// <summary>Un groupe de sous-zones dans une zone.</summary>
public sealed record SiteMapGroupInput(string? Title, SiteMapSubAreaInput[] SubAreas, string? Id = null);

/// <summary>
/// Une entrée de navigation : soit une table (sa vue par défaut s'ouvre), soit une URL — jamais les
/// deux, la plateforme en ignorerait une sans dire laquelle.
/// </summary>
public sealed record SiteMapSubAreaInput(string? Title, string? Entity = null, string? Url = null, string? Id = null);

/// <summary>Un composant present dans l'application, tel que la plateforme le rend.</summary>
public sealed record AppComponentView(string Type, Guid Id, string? Name);

/// <summary>
/// Le plan de site d'une application, lu (#124).
/// </summary>
/// <param name="SiteMapId">Absent quand l'application n'a pas de plan de site.</param>
/// <param name="UniqueName">
/// Le nom unique. Il dit qui l'a écrit : <c>sitemap_&lt;appId&gt;</c> est le nôtre, tout autre nom
/// vient du maker portal ou d'une solution importée.
/// </param>
/// <param name="Warning">
/// Ce qui empêche de traiter cette lecture comme un cas nominal : aucun plan, plusieurs plans, ou un
/// plan que D365ConsultantAgent n'a pas écrit. Nul quand rien n'appelle de précaution.
/// </param>
public sealed record AppSiteMapView(
    Guid AppId,
    Guid? SiteMapId,
    string? UniqueName,
    IReadOnlyList<SiteMapAreaInput> Areas,
    string? Warning);

/// <summary>Une application de l'environnement, telle qu'on la retrouve pour la reprendre.</summary>
public sealed record AppSummaryView(Guid AppId, string Name, string UniqueName, bool IsManaged);
