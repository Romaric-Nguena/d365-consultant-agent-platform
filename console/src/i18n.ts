import { createContext, useContext } from "react";

/**
 * Internationalisation de la console — **sans dépendance**.
 *
 * Deux langues et ~150 clés : `react-i18next` apporterait pluriels, namespaces et chargement
 * paresseux dont aucun n'est utile ici, contre 40 Ko et une dépendance à suivre. Le contrat tient en
 * une fonction `t(clé)` et une interpolation `{nom}`.
 *
 * ## Vocabulaire (décision du donneur d'ordre, 28/07 — « option B »)
 *
 * Les premiers clients sont anglophones (UK, Canada) et « ESN » ne fait pas partie de leur jargon :
 *
 * | Interne (inchangé)   | Affiché FR      | Affiché EN     |
 * |----------------------|-----------------|----------------|
 * | ESN                  | Organisation    | Organization   |
 * | Client (d'une ESN)   | Environnement   | Environment    |
 *
 * ⚠️ **Seul l'affichage change.** Les identifiants techniques — `esnId`, `ff_esn`, `/api/esns`, et
 * surtout l'URL de connecteur `/mcp/{esnId}/{envCode}` — restent tels quels : les renommer casserait
 * les connecteurs déjà branchés chez les clients, pour aucun gain visible.
 *
 * « Directory » avait été envisagé pour l'ESN : écarté, car dans ce produit « annuaire / directory »
 * désigne déjà l'annuaire Entra (`EntraTenantId`, guide d'accès). La collision aurait rendu la
 * documentation incompréhensible.
 */
export type Lang = "fr" | "en";

const dictionary = {
  // --- Commun ---------------------------------------------------------------------------
  "common.save": { fr: "Enregistrer", en: "Save" },
  "common.cancel": { fr: "Annuler", en: "Cancel" },
  "common.reload": { fr: "Recharger", en: "Reload" },
  "common.remove": { fr: "Retirer", en: "Remove" },
  "common.attach": { fr: "Rattacher", en: "Attach" },
  "common.none": { fr: "aucun", en: "none" },
  "common.since": { fr: "Depuis le", en: "Since" },
  "common.state": { fr: "État", en: "State" },
  "common.active": { fr: "actif", en: "active" },
  "common.suspended": { fr: "suspendu", en: "suspended" },
  "common.suspend": { fr: "Suspendre", en: "Suspend" },
  "common.resume": { fr: "Réactiver", en: "Resume" },
  // #82 — archivé n'est pas suspendu : suspendu est temporaire et on compte reprendre, archivé
  // est définitif. Le vocabulaire doit porter cette différence, sinon l'écran ne la porte pas.
  "common.archive": { fr: "Archiver", en: "Archive" },
  "common.unarchive": { fr: "Rouvrir", en: "Reopen" },
  "common.archived": { fr: "Archivé", en: "Archived" },
  "common.identifier": { fr: "Identifiant", en: "Identifier" },
  "common.name": { fr: "nom", en: "name" },
  "common.month": { fr: "mois", en: "month" },
  "common.calls": { fr: "Appels", en: "Calls" },
  "common.quantity": { fr: "Quantité", en: "Quantity" },
  "common.loading": { fr: "Chargement…", en: "Loading…" },
  "common.working": { fr: "Traitement en cours…", en: "Working…" },
  "common.advanced": { fr: "Options avancées", en: "Advanced options" },

  // --- Navigation et barre haute ---------------------------------------------------------
  "app.subtitle": { fr: "Console d'administration", en: "Administration console" },
  "nav.organizations": { fr: "Organisations", en: "Organizations" },
  "nav.environments": { fr: "Environnements", en: "Environments" },
  "nav.menu": { fr: "Menu de navigation", en: "Navigation menu" },
  "nav.access": { fr: "Accès", en: "Access" },
  "nav.activity": { fr: "Suivi", en: "Activity" },
  "nav.usage": { fr: "Consommation", en: "Usage" },
  "topbar.editor": { fr: "Éditeur D365ConsultantAgent", en: "D365ConsultantAgent editor" },
  "topbar.theme": { fr: "Thème clair / sombre", en: "Light / dark theme" },
  "topbar.language": { fr: "Langue", en: "Language" },
  "topbar.account": { fr: "Compte", en: "Account" },
  "topbar.signOut": { fr: "Se déconnecter", en: "Sign out" },
  "topbar.signedInAs": { fr: "Connecté en tant que", en: "Signed in as" },
  "topbar.noAuth": { fr: "DevAuth — aucune authentification", en: "DevAuth — no authentication" },
  "topbar.noAuthHint": {
    fr: "Mode développement : l'API n'authentifie et n'autorise personne.",
    en: "Development mode: the API authenticates and authorises no one.",
  },
  "session.expiredTitle": { fr: "Session expirée", en: "Session expired" },
  "session.expiredBody": {
    fr: "Votre session a expiré. Reconnectez-vous pour continuer — les données affichées ne sont plus à jour.",
    en: "Your session has expired. Sign in again to continue — what you see is no longer up to date.",
  },
  "session.signInAgain": { fr: "Se reconnecter", en: "Sign in again" },
  "footer.environmentCount": { fr: "{n} environnement(s)", en: "{n} environment(s)" },

  // --- Environnements (ex-« clients ») ----------------------------------------------------
  "env.title": { fr: "Environnements", en: "Environments" },
  "env.onboard": { fr: "＋ Onboarder un environnement", en: "＋ Onboard an environment" },
  "env.column.name": { fr: "Environnement", en: "Environment" },
  "env.column.connector": { fr: "Connecteur", en: "Connector" },
  "env.column.created": { fr: "Créé le", en: "Created" },
  "env.empty": { fr: "Aucun environnement — commencez par en onboarder un.", en: "No environment yet — start by onboarding one." },
  "env.attachTo": { fr: "rattacher à une organisation…", en: "attach to an organization…" },
  "env.notAttached": { fr: "— non rattaché à une organisation", en: "— not attached to an organization" },
  "env.connector": { fr: "Connecteur MCP", en: "MCP connector" },
  "env.publisher": { fr: "Éditeur Dataverse utilisé", en: "Dataverse publisher in use" },
  "env.conventions": { fr: "Conventions de nommage (avancé)", en: "Naming conventions (advanced)" },
  "env.conventionsHint": {
    fr: "Laissez vide pour utiliser les conventions de votre organisation. Format JSON, par ex.",
    en: "Leave empty to inherit your organization's conventions. JSON format, e.g.",
  },
  "env.saved": { fr: "Conventions enregistrées.", en: "Conventions saved." },
  "env.suspended": { fr: "Environnement suspendu : toute écriture est coupée immédiatement.", en: "Environment suspended: every write is cut off immediately." },
  "env.archived": { fr: "Client archivé : il sort des listes, rien n'est supprimé.", en: "Client archived: it leaves the lists, nothing is deleted." },
  "env.unarchived": { fr: "Client rouvert.", en: "Client reopened." },
  "env.showArchived": { fr: "Voir les archivés", en: "Show archived" },
  "env.resumed": { fr: "Environnement réactivé : les agents peuvent de nouveau écrire.", en: "Environment resumed: agents can write again." },
  "env.attached": { fr: "« {name} » rattaché — son connecteur est prêt.", en: "“{name}” attached — its connector is ready." },
  "env.onboarded": { fr: "Environnement onboardé — connexions testées et éditeur choisi.", en: "Environment onboarded — connections tested and publisher chosen." },

  // --- Connexions -------------------------------------------------------------------------
  "conn.dataverse": { fr: "Environnement Dataverse", en: "Dataverse environment" },
  "conn.ado": { fr: "Azure DevOps", en: "Azure DevOps" },
  "conn.url": { fr: "URL", en: "URL" },
  "conn.clientId": { fr: "ID d'application (client)", en: "Application (client) ID" },
  "conn.tenantId": { fr: "ID de l'annuaire (locataire)", en: "Directory (tenant) ID" },
  "conn.secretName": { fr: "nom du secret", en: "secret name" },
  "conn.patName": { fr: "nom du secret (PAT)", en: "secret name (PAT)" },
  "conn.org": { fr: "Organisation Azure DevOps", en: "Azure DevOps organization" },
  "conn.project": { fr: "Projet", en: "Project" },
  "conn.repo": { fr: "Dépôt", en: "Repository" },
  "conn.targetBranch": { fr: "branche cible des PR", en: "pull request target branch" },
  "conn.deliveryState": { fr: "état du ticket à la livraison", en: "work item state at delivery" },
  "conn.deliveryNoChange": { fr: "— ne pas changer l'état —", en: "— leave the state unchanged —" },
  "conn.save": { fr: "Enregistrer les connexions", en: "Save connections" },
  "conn.saved": { fr: "Connexions enregistrées.", en: "Connections saved." },
  "conn.test": { fr: "Tester les connexions", en: "Test connections" },
  "conn.testing": { fr: "Test en cours…", en: "Testing…" },
  "conn.connected": { fr: "✓ Connecté", en: "✓ Connected" },
  "conn.failed": { fr: "✕ Échec", en: "✕ Failed" },
  "conn.secretsNote": {
    fr: "🔒 Seuls les noms des secrets sont affichés — leurs valeurs restent dans le coffre et ne transitent jamais par cette console.",
    en: "🔒 Only secret names are shown — their values stay in the vault and never pass through this console.",
  },
  "conn.publishers": { fr: "Voir les éditeurs disponibles", en: "Show available publishers" },
  "conn.publishersLoaded": { fr: "Éditeurs chargés.", en: "Publishers loaded." },
  "conn.publishersOf": { fr: "Éditeurs de cet environnement", en: "Publishers of this environment" },
  "conn.choosePublisher": { fr: "choisir l'éditeur utilisé par D365ConsultantAgent", en: "choose the publisher D365ConsultantAgent will use" },
  "conn.select": { fr: "— sélectionner —", en: "— select —" },
  "conn.publisherChosen": { fr: "Éditeur « {name} » retenu pour cet environnement.", en: "Publisher “{name}” selected for this environment." },
  "conn.deliveryStateWarning": {
    fr: "« {state} » n'est pas un état accepté par ce projet — la mise à jour du ticket sera refusée à la livraison. Choisissez-en un dans la liste.",
    en: "“{state}” is not a state this project accepts — the work item update will be refused at delivery. Pick one from the list.",
  },
  "conn.deliveryStateUnreadable": {
    fr: "⚠️ Impossible de lire les états du process Azure DevOps de cet environnement{detail} — saisie libre : vérifiez l'orthographe, sinon la mise à jour du ticket sera refusée à la livraison.",
    en: "⚠️ Could not read this environment's Azure DevOps process states{detail} — free text: check the spelling, or the work item update will be refused at delivery.",
  },

  // --- Dépôts de sources -------------------------------------------------------------------
  "src.title": { fr: "Dépôts de code source à indexer", en: "Source repositories to index" },
  "src.hint": {
    fr: "Les dépôts du projet Azure DevOps qui portent le code source (plugins, web resources). Ils sont lus pour l'analyse et la reprise de l'existant — distincts du dépôt de livraison ci-dessus, même si c'est souvent le même. Plusieurs dépôts possibles.",
    en: "The Azure DevOps project repositories holding the source code (plug-ins, web resources). They are read for analysis and to pick up existing work — distinct from the delivery repository above, though often the same. Several are allowed.",
  },
  "src.repo": { fr: "Dépôt", en: "Repository" },
  "src.branch": { fr: "Branche indexée", en: "Indexed branch" },
  "src.indexed": { fr: "Indexé", en: "Indexed" },
  "src.delivery": { fr: "livraison", en: "delivery" },
  "src.unreadable": {
    fr: "⚠️ Impossible de lire les dépôts du projet Azure DevOps{detail} — vérifiez la connexion ci-dessus, puis rechargez.",
    en: "⚠️ Could not read the Azure DevOps project repositories{detail} — check the connection above, then reload.",
  },

  // --- Organisations (ex-« ESN ») -----------------------------------------------------------
  "org.title": { fr: "Organisations abonnées", en: "Subscribed organizations" },
  "org.onboard": { fr: "＋ Onboarder une organisation", en: "＋ Onboard an organization" },
  "org.column.name": { fr: "Organisation", en: "Organization" },
  "org.column.number": { fr: "N°", en: "No." },
  "org.column.environments": { fr: "Environnements", en: "Environments" },
  "org.column.isolation": { fr: "Isolation", en: "Isolation" },
  "org.empty": { fr: "Aucune organisation — commencez par en onboarder une.", en: "No organization yet — start by onboarding one." },
  "org.create": { fr: "Onboarder une organisation", en: "Onboard an organization" },
  "org.createName": { fr: "nom de l'organisation", en: "organization name" },
  "org.creating": { fr: "Création…", en: "Creating…" },
  "org.createAction": { fr: "Créer l'organisation", en: "Create organization" },
  "org.createHint": {
    fr: "Un numéro lui sera attribué automatiquement — il apparaîtra dans l'URL des connecteurs de ses environnements. Ensuite, invitez son administrateur : il onboardera lui-même ses environnements.",
    en: "A number will be assigned automatically — it appears in the connector URL of its environments. Then invite its administrator: they will onboard their own environments.",
  },
  "org.created": { fr: "Organisation « {name} » onboardée.", en: "Organization “{name}” onboarded." },
  "org.suspend": { fr: "Suspendre l'organisation", en: "Suspend organization" },
  "org.resume": { fr: "Réactiver l'organisation", en: "Resume organization" },
  "org.suspendedNotice": {
    fr: "Organisation suspendue : l'écriture est coupée sur ses {n} environnement(s). Les lectures continuent — un consultant peut consulter, pas modifier.",
    en: "Organization suspended: writes are cut off on its {n} environment(s). Reads still work — a consultant can look, not change.",
  },
  "org.suspendedDone": { fr: "Organisation suspendue : l'écriture est coupée sur tous ses environnements.", en: "Organization suspended: writes are cut off on all its environments." },
  "org.resumedDone": { fr: "Organisation réactivée : ses environnements peuvent de nouveau écrire.", en: "Organization resumed: its environments can write again." },
  "org.confirmSuspend": {
    fr: "Suspendre « {name} » ? L'écriture sera coupée immédiatement sur ses {n} environnement(s).",
    en: "Suspend “{name}”? Writes will be cut off immediately on its {n} environment(s).",
  },
  "org.column.status": { fr: "Statut", en: "Status" },
  "org.isolated": { fr: "dédiée", en: "dedicated" },
  "org.shared": { fr: "mutualisée", en: "shared" },
  "org.isolatedHint": { fr: "coffre, conteneur et base propres à cette organisation", en: "vault, container and database dedicated to this organization" },
  "org.sharedHint": { fr: "ressources partagées de la plateforme", en: "shared platform resources" },
  "org.connectorPrefix": { fr: "Préfixe des connecteurs", en: "Connector prefix" },
  "org.subscribedSince": { fr: "Abonnée depuis", en: "Subscribed since" },
  "org.stored": { fr: "Informations enregistrées", en: "Stored details" },
  "org.entraDirectory": {
    fr: "annuaire Entra dédié (vide = annuaire unique de la plateforme)",
    en: "dedicated Entra directory (empty = the platform's single directory)",
  },
  "org.conventions": { fr: "conventions de nommage héritées par ses environnements (JSON, optionnel)", en: "naming conventions inherited by its environments (JSON, optional)" },
  "org.saved": { fr: "Fiche de l'organisation enregistrée.", en: "Organization details saved." },
  "org.environments": { fr: "Ses environnements", en: "Its environments" },
  "org.noEnvironments": { fr: "Aucun environnement — son administrateur les onboarde depuis son espace.", en: "No environment — its administrator onboards them from their own space." },
  "org.admins": { fr: "Qui administre cette organisation", en: "Who administers this organization" },
  "org.person": { fr: "Personne", en: "Person" },
  "org.noAdmins": { fr: "Personne — invitez son administrateur ci-dessous.", en: "Nobody — invite its administrator below." },
  "org.attachPerson": { fr: "rattacher une personne déjà présente dans l'annuaire (email ou identifiant)", en: "attach someone already in the directory (email or identifier)" },
  "org.accessGranted": { fr: "Accès accordé.", en: "Access granted." },
  "org.accessRemoved": { fr: "Accès retiré à « {name} ».", en: "Access removed from “{name}”." },
  "org.inviteHint": {
    fr: "Pour quelqu'un qui n'est pas encore dans l'annuaire, utilisez « Inviter un administrateur » : l'invitation crée le compte, assigne son rôle et le rattache en un geste.",
    en: "For someone not yet in the directory, use “Invite an administrator”: the invitation creates the account, assigns the role and attaches them in one step.",
  },

  // --- Invitation ---------------------------------------------------------------------------
  "invite.title": { fr: "Inviter un administrateur", en: "Invite an administrator" },
  "invite.hint": {
    fr: "Saisissez l'email professionnel de l'administrateur : la console l'invite (invité Entra), lui assigne le rôle Esn.Admin et le rattache à son organisation — il peut se connecter et ne voit que son espace.",
    en: "Enter the administrator's work email: the console invites them (Entra guest), assigns the Esn.Admin role and attaches them to their organization — they can sign in and see only their own space.",
  },
  "invite.email": { fr: "email de l'administrateur", en: "administrator email" },
  "invite.action": { fr: "Inviter →", en: "Invite →" },
  "invite.sending": { fr: "Invitation…", en: "Inviting…" },
  "invite.sent": { fr: "Invitation envoyée à {email} et identité rattachée à l'organisation.", en: "Invitation sent to {email} and identity attached to the organization." },
  "invite.roleAssigned": { fr: "Rôle assigné — il peut se connecter dès qu'il accepte l'invitation.", en: "Role assigned — they can sign in as soon as they accept the invitation." },
  "invite.roleMissing": { fr: "⚠️ Il ne pourra PAS encore se connecter : deux réglages restent à faire dans Entra.", en: "⚠️ They will NOT be able to sign in yet: two settings remain to be done in Entra." },
  "invite.redeemUrl": { fr: "Lien d'activation (si l'email tarde) :", en: "Activation link (if the email is slow):" },

  // --- Consommation ---------------------------------------------------------------------------
  "usage.byOrg": { fr: "Consommation par organisation", en: "Usage by organization" },
  "usage.totalByKind": { fr: "Total par nature", en: "Total by kind" },
  "usage.kind": { fr: "Nature", en: "Kind" },
  "usage.unit": { fr: "Unité", en: "Unit" },
  "usage.none": { fr: "Aucun usage sur la période.", en: "No usage in this period." },
  "usage.byEnvironment": { fr: "Détail par environnement", en: "Breakdown by environment" },
  "access.title": { fr: "Accès au connecteur", en: "Connector access" },
  "access.who": { fr: "Qui peut utiliser ce connecteur", en: "Who may use this connector" },
  "access.allow": { fr: "Autoriser", en: "Allow" },
  "access.allowedId": { fr: "Identifiant autorisé", en: "Allowed identifier" },
  "access.nobody": { fr: "Personne n'est encore autorisé sur ce connecteur.", en: "Nobody is allowed on this connector yet." },
  "common.refresh": { fr: "Rafraîchir", en: "Refresh" },
  "usage.title": { fr: "Consommation", en: "Usage" },
  "usage.trend": { fr: "Appels par mois", en: "Calls per month" },
  "usage.detail": { fr: "Détail du mois", en: "Monthly detail" },
  "usage.breakdown": { fr: "Répartition du mois", en: "This month's breakdown" },
  "usage.monthTotal": { fr: "Appels ce mois", en: "Calls this month" },
  "usage.kindCount": { fr: "Natures d'appel", en: "Kinds of call" },
  "usage.peakMonth": { fr: "Mois le plus chargé", en: "Busiest month" },
  "usage.export": { fr: "Exporter (CSV)", en: "Export (CSV)" },
  "usage.report": { fr: "Rapport", en: "Report" },
  "usage.basis": {
    fr: "Base de facturation du mois : ce qui a été réellement consommé sur cet environnement.",
    en: "This month's billing basis: what was actually consumed on this environment.",
  },
  "usage.empty": { fr: "Aucune consommation sur la période.", en: "No usage in this period." },
  // --- Suivi -------------------------------------------------------------------------------
  "act.openTickets": { fr: "Tickets en cours", en: "Open tickets" },
  "act.refusedWrites24": { fr: "Écritures refusées (24 h)", en: "Refused writes (24 h)" },
  "act.refusedLogins24": { fr: "Connexions refusées (24 h)", en: "Refused sign-ins (24 h)" },
  "act.envState": { fr: "État de l'environnement", en: "Environment state" },
  "act.nothing": { fr: "Rien à signaler sur les dernières 24 heures.", en: "Nothing to report over the last 24 hours." },
  "act.tickets": { fr: "Tickets", en: "Tickets" },
  "act.ticket": { fr: "Ticket", en: "Ticket" },
  "act.fixSolution": { fr: "Solution FIX", en: "FIX solution" },
  "act.summary": { fr: "Résumé", en: "Summary" },
  "act.updated": { fr: "Mis à jour", en: "Updated" },
  "act.noTicket": { fr: "Aucun ticket traité pour cet environnement.", en: "No ticket processed for this environment." },
  "act.locks": { fr: "Composants verrouillés", en: "Locked components" },
  "act.component": { fr: "Composant", en: "Component" },
  "act.expires": { fr: "Expire", en: "Expires" },
  "act.refusals24": { fr: "Refus (24 h)", en: "Refusals (24 h)" },
  "act.refusedWrites": { fr: "Écritures refusées", en: "Refused writes" },
  "act.when": { fr: "Quand", en: "When" },
  "act.operation": { fr: "Opération", en: "Operation" },
  "act.actor": { fr: "Auteur", en: "Actor" },
  "act.refusedLogins": { fr: "Connexions refusées", en: "Refused sign-ins" },
  "act.status": { fr: "Statut", en: "Status" },
  "act.reason": { fr: "Motif", en: "Reason" },
  "act.identity": { fr: "Identité", en: "Identity" },

  // --- Assistant d'onboarding ----------------------------------------------------------------
  "wiz.title": { fr: "Onboarder un environnement", en: "Onboard an environment" },
  "wiz.create": { fr: "Créer l'environnement", en: "Create environment" },
  "wiz.saveConnections": { fr: "Enregistrer les connexions", en: "Save connections" },
  "wiz.testIntro": {
    fr: "On vérifie que D365ConsultantAgent peut réellement se connecter à Dataverse et à Azure DevOps.",
    en: "We check that D365ConsultantAgent can actually connect to Dataverse and to Azure DevOps.",
  },
  "wiz.sourceRepos": { fr: "Dépôts de code source à indexer", en: "Source repositories to index" },
  "wiz.branch": { fr: "Branche", en: "Branch" },
  "wiz.index": { fr: "Indexer", en: "Index" },
  "wiz.toPublisher": { fr: "Connexions OK, choisir l'éditeur", en: "Connections OK, choose the publisher" },
  "wiz.useThisPublisher": { fr: "Utiliser cet éditeur", en: "Use this publisher" },
  "wiz.createPublisher": { fr: "Créer l'éditeur", en: "Create publisher" },
  "wiz.connectorForConsultant": { fr: "Connecteur MCP à remettre au consultant", en: "MCP connector to hand to the consultant" },
  "wiz.notAttached": {
    fr: "Cet environnement n'est rattaché à aucune organisation : l'URL apparaîtra dans l'onglet Accès une fois rattaché.",
    en: "This environment is not attached to any organization: the URL will appear in the Access tab once it is.",
  },
  "wiz.publisherHint": {
    fr: "L'éditeur (publisher Dataverse) porte le préfixe de tout ce que D365ConsultantAgent crée dans cet environnement. Choisissez-en un existant, ou créez-en un dédié.",
    en: "The publisher carries the prefix of everything D365ConsultantAgent creates in this environment. Pick an existing one, or create a dedicated one.",
  },
  "wiz.lastStep": {
    fr: "Dernière étape : dans l'onglet Accès, autorisez les consultants qui pourront utiliser ce connecteur. Sans autorisation, l'URL seule ne donne rien.",
    en: "Last step: in the Access tab, allow the consultants who may use this connector. Without that, the URL alone grants nothing.",
  },
  "wiz.finish": { fr: "Terminer", en: "Finish" },
  "wiz.step.environment": { fr: "Environnement", en: "Environment" },
  "wiz.step.test": { fr: "Test", en: "Test" },
  "wiz.step.publisher": { fr: "Éditeur", en: "Publisher" },
  "wiz.step.connections": { fr: "Connexions", en: "Connections" },
  "wiz.step.done": { fr: "Terminé", en: "Done" },


  // --- Assistant d'onboarding : etape 1, l'environnement --------------------------------------
  "wiz.attachToOrg": { fr: "organisation à laquelle rattacher cet environnement", en: "organization to attach this environment to" },
  "wiz.noOrgYet": { fr: "— aucune organisation : créez-en une d'abord —", en: "— no organization: create one first —" },
  "wiz.envName": { fr: "nom de l'environnement", en: "environment name" },
  "wiz.envCode": { fr: "code d'environnement", en: "environment code" },
  "wiz.envCodeHint": {
    fr: "Le code d'environnement apparaît dans l'URL du connecteur (par ex. {examples}) et doit être unique chez vous. Laissé vide, il reprend l'identifiant.",
    en: "The environment code appears in the connector URL (e.g. {examples}) and must be unique within your organization. Left empty, it reuses the identifier.",
  },
  "wiz.dataverseUrl": { fr: "URL de l'environnement", en: "environment URL" },
  "wiz.vaultSecretName": { fr: "nom du secret dans le coffre", en: "secret name in the vault" },
  "wiz.orgId": { fr: "Org Id Dataverse (optionnel)", en: "Dataverse Org Id (optional)" },
  "wiz.processHint": {
    fr: "Ces deux réglages dépendent du process Azure DevOps de cet environnement : un projet en process « Basic » utilise {basic}, un projet Agile {agile}. Laissés vides, les valeurs par défaut de la plateforme s'appliquent — et une valeur qui n'existe pas là-bas fera échouer la mise à jour du ticket au moment de livrer.",
    en: "These two settings depend on this environment's Azure DevOps process: a project on the “Basic” process uses {basic}, an Agile project {agile}. Left empty, the platform defaults apply — and a value that does not exist there will make the work item update fail at delivery time.",
  },
  "wiz.secretsHint": {
    fr: "🔒 Aucun mot de passe ne transite par cette console : indiquez seulement le {name} du secret rangé dans le coffre Azure. L'utilisateur applicatif Dataverse et le jeton Azure DevOps sont créés dans l'environnement lui-même, par son administrateur.",
    en: "🔒 No password passes through this console: give only the {name} of the secret stored in the Azure vault. The Dataverse application user and the Azure DevOps token are created in the environment itself, by its administrator.",
  },
  "wiz.sourceReposHint": { fr: "Les dépôts qui portent le {code} (plug-ins, web resources) et que D365ConsultantAgent doit indexer pour analyser l'existant.", en: "The repositories holding the {code} (plug-ins, web resources) that D365ConsultantAgent must index to analyse existing work." },
  "wiz.sourceCode": { fr: "code source", en: "source code" },
  "wiz.existingPublisher": { fr: "éditeur existant", en: "existing publisher" },
  "wiz.orCreatePublisher": { fr: "ou créer un nouvel éditeur", en: "or create a new publisher" },
  "wiz.publisherPrefix": { fr: "préfixe des composants", en: "component prefix" },
  "wiz.optionSetPrefix": { fr: "préfixe des choix (optionnel)", en: "option set prefix (optional)" },
  "wiz.done": { fr: "Environnement « {name} » onboardé — prêt à traiter des tickets.", en: "Environment “{name}” onboarded — ready to handle tickets." },

  // --- Acces -----------------------------------------------------------------------------------
  "access.hint": {
    fr: "Seules les personnes listées ici y ont accès. Ajoutez l'identifiant Entra du consultant — ou celui de son connecteur dédié — pour lui ouvrir cet environnement.",
    en: "Only the people listed here have access. Add the consultant's Entra identifier — or that of their dedicated connector — to open this environment to them.",
  },
  "access.identityToAllow": { fr: "identifiant Entra à autoriser", en: "Entra identifier to allow" },
  "access.noConnector": {
    fr: "Cet environnement n'a pas encore de connecteur : il n'est rattaché à aucune organisation.",
    en: "This environment has no connector yet: it is not attached to any organization.",
  },

  // --- Suivi (complements) ---------------------------------------------------------------------
  "act.type": { fr: "Type", en: "Type" },
  "act.inProgress": { fr: "en cours", en: "in progress" },
  "act.expired": { fr: "périmé", en: "expired" },
  "act.targetConnector": { fr: "Connecteur visé", en: "Target connector" },

  // --- Divers ----------------------------------------------------------------------------------
  "act.alertSuspendedWrites": {
    fr: "Cet environnement est suspendu mais des écritures y sont tentées — un agent travaille sur un environnement coupé.",
    en: "This environment is suspended yet writes are being attempted — an agent is working on a cut-off environment.",
  },
  "act.alertWriteSpike": {
    fr: "{n} écritures refusées sur 24 h — plan non approuvé, ou tentatives répétées.",
    en: "{n} writes refused over 24 h — unapproved plan, or repeated attempts.",
  },
  "act.alertLoginSpike": {
    fr: "{n} connexions refusées sur 24 h — jetons invalides ou accès non autorisés répétés.",
    en: "{n} sign-ins refused over 24 h — invalid tokens or repeated unauthorized access.",
  },
  "access.granted": { fr: "Accès accordé à « {id} ».", en: "Access granted to “{id}”." },
  "access.removed": { fr: "Accès retiré.", en: "Access removed." },
  "access.copy": { fr: "Copier", en: "Copy" },
  "access.copied": { fr: "✓ Copié", en: "✓ Copied" },
  "env.deliveryStatePlaceholder": { fr: "Terminé, En cours…", en: "Done, Doing…" },
  "usage.noEnvironment": { fr: "Cette organisation n'a pas encore d'environnement.", en: "This organization has no environment yet." },
} as const;

export type TranslationKey = keyof typeof dictionary;

/** Langue par défaut : celle du navigateur si on la parle, français sinon. */
export function detectLang(): Lang {
  const stored = localStorage.getItem("ff-lang");
  if (stored === "fr" || stored === "en") {
    return stored;
  }

  return navigator.language?.toLowerCase().startsWith("en") ? "en" : "fr";
}

export function translate(lang: Lang, key: TranslationKey, values?: Record<string, string | number>): string {
  const entry = dictionary[key];
  // Une clé absente rend la clé elle-même : visible à l'écran, donc corrigée — bien mieux qu'une
  // chaîne vide, qui laisserait un trou silencieux dans l'interface.
  const text: string = entry ? entry[lang] : key;

  return values
    ? text.replace(/\{(\w+)\}/g, (whole, name) => String(values[name] ?? whole))
    : text;
}

export const LangContext = createContext<{ lang: Lang; setLang: (lang: Lang) => void }>({
  lang: "fr",
  setLang: () => {},
});

export function useT() {
  const { lang, setLang } = useContext(LangContext);
  return {
    lang,
    setLang,
    t: (key: TranslationKey, values?: Record<string, string | number>) => translate(lang, key, values),
  };
}
