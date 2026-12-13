// Thin client of the AdminApi (F-401/F-402). Dev: the Vite proxy forwards /api to
// http://localhost:5210 — no secret ever transits through the console (I9: pointers only).

export interface Tenant {
  schema: string;
  displayName: string;
  createdAtUtc: string;
  isSuspended: boolean;
  /**
   * Date d'archivage, ou null si le client est vivant (#82). Archivé n'est pas suspendu :
   * suspendu est temporaire et on compte reprendre, archivé est définitif. Rien n'est détruit —
   * l'historique reste consultable, le client sort seulement des listes par défaut.
   */
  archivedAtUtc: string | null;
  /** F-1004 — URL de connecteur `/mcp/{esnId}/{envCode}` (null si l'env n'est pas rattaché à une ESN). */
  connectorPath: string | null;
  /** Numéro de l'ESN propriétaire (null si le client n'est rattaché à aucune). */
  esnShortId: number | null;
}

export interface Profile {
  id: string;
  name: string;
  defaultPublisher: string | null;
  allowedPublishersJson: string | null;
  namingConventionsJson: string | null;
  writeScopeJson: string | null;
  connectionsJson: string | null;
  isSuspended: boolean;
}

export interface Run {
  id: string;
  workItemId: string;
  type: string;
  state: string;
  summary: string | null;
  fixSolutionUniqueName: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
  closedAtUtc: string | null;
}

export interface Lock {
  componentType: string;
  componentId: string;
  runId: string;
  workItemId: string;
  acquiredAtUtc: string;
  expiresAtUtc: string;
  isExpired: boolean;
}

export interface UsageRow {
  month: string;
  kind: string;
  unit: string;
  calls: number;
  quantity: number;
}

/** F-802 — identité de l'appelant, pour dériver la visibilité de la console de son rôle. */
export interface Me {
  authMode: "DevAuth" | "EasyAuth";
  role: string | null;
  isEditor: boolean;
  canWrite: boolean;
  esnId: string | null;
  esnName: string | null;
  /**
   * Identité affichable de l'appelant. `null` en DevAuth — l'API n'y authentifie personne, et
   * afficher un utilisateur de façade mentirait dans le mode où ça compte le plus. `null` aussi
   * en EasyAuth quand le jeton ne porte pas le claim : on n'invente pas de nom.
   */
  userName: string | null;
  userEmail: string | null;
  /** URL publique du serveur MCP, servie par l'API (jamais devinée côté navigateur). */
  mcpBaseUrl: string;
}

/** F-701/F-802 — rattachement d'une identité Entra (oid / appId) à l'environnement d'un client. */
export interface Identity {
  identityId: string;
  tenantSchema: string;
  createdAtUtc: string;
}

/** F-803 — fiche d'une ESN pour la console Éditeur (annuaire + nb de clients + état de config). */
export interface EsnSummary {
  id: string;
  /** F-1001 — ID public court (4 chiffres) porté dans l'URL de connecteur. */
  shortId: number;
  name: string;
  entraTenantId: string | null;
  namingConventionsJson: string | null;
  createdAtUtc: string;
  clientCount: number;
  /** « isolated » quand l'ESN a son propre coffre et son conteneur dédiés (offre premium). */
  isolation: "isolated" | "shared";
  /**
   * Proposition #29/#41 — suspension au niveau de l'organisation : l'écriture est coupée sur TOUS
   * ses environnements. Le serveur exposait déjà ce drapeau et le faisait respecter ; la console ne
   * le déclarait pas, donc ne pouvait ni l'afficher ni le lever.
   */
  isSuspended: boolean;
}

/** F-707 — un dépôt du projet Azure DevOps du client, proposé à la sélection. */
export interface AdoRepo {
  name: string;
  /** Branche par défaut du dépôt : évite de proposer « main » à un client dont le tronc diffère. */
  defaultBranch: string | null;
}

/** F-707 — un dépôt de code source retenu pour l'indexation. */
export interface SourceRepo {
  repo: string;
  branch: string;
}

/** F-1005 — une identité rattachée à une ESN : qui administre cet espace. */
export interface EsnIdentityRow {
  identityId: string;
  displayName: string | null;
  createdAtUtc: string;
}

/** F-1006 — résultat d'une invitation d'admin d'ESN (Graph si activé, sinon marche à suivre manuelle). */
export interface EsnInvite {
  esnId: string;
  automated: boolean;
  /** Rôle `Esn.Admin` assigné : sans lui l'invité existe mais ne peut pas se connecter (AADSTS50105). */
  roleAssigned: boolean;
  oid: string | null;
  redeemUrl: string | null;
  note: string | null;
}

/** F-803 — usage agrégé d'une ESN (somme sur ses clients) pour la facturation par ESN. */
export interface EsnUsage {
  esnId: string;
  esnName: string;
  month: string | null;
  perClient: { schema: string; displayName: string; calls: number; quantity: number }[];
  totals: { kind: string; unit: string; calls: number; quantity: number }[];
}

/** F-902/F-903 — refus de la gate d'écriture d'un client (ff_actionlog), + signal de pic. */
export interface TenantSecurity {
  schema: string;
  windowMinutes: number;
  refusalCount: number;
  spike: boolean;
  refusals: { occurredAtUtc: string; tool: string; actor: string | null; workItemId: string; runId: string }[];
}

/** F-902/F-903 — refus d'authentification (401/403) captés au niveau MCP, cadrés par ESN. */
export interface AuthDenials {
  windowMinutes: number;
  count: number;
  spike: boolean;
  denials: {
    occurredAtUtc: string;
    status: number;
    reason: string | null;
    identity: string | null;
    appId: string | null;
    esnTenantId: string | null;
    path: string;
  }[];
}

/**
 * Suivi des appels en cours, mesuré **ici** plutôt que dans chaque écran : la console ne montrait
 * rien pendant qu'elle travaillait, donc un clic sans effet visible laissait croire à une panne.
 * Instrumenter la couche d'appel couvre tous les boutons — y compris ceux qui seront ajoutés
 * ensuite — là où un état `busy` par composant s'oublie au premier écran suivant.
 *
 * Les **écritures** sont comptées à part des lectures : cliquer sur un bouton mérite un indicateur
 * franc, alors qu'un simple chargement de tableau ne doit pas voler l'écran à l'utilisateur.
 */
type Activity = { reads: number; writes: number };

const activity: Activity = { reads: 0, writes: 0 };
const activityListeners = new Set<(state: Activity) => void>();

export function onActivity(listener: (state: Activity) => void): () => void {
  activityListeners.add(listener);
  listener({ ...activity });
  return () => activityListeners.delete(listener);
}

function trackActivity(isWrite: boolean, delta: number) {
  if (isWrite) {
    activity.writes += delta;
  } else {
    activity.reads += delta;
  }

  activityListeners.forEach((listener) => listener({ ...activity }));
}

async function request<T>(method: string, url: string, body?: unknown): Promise<T> {
  const isWrite = method !== "GET";
  trackActivity(isWrite, 1);
  try {
    return await send<T>(method, url, body);
  } finally {
    // Dans le `finally` : un appel qui échoue doit lever l'indicateur comme un appel qui réussit,
    // sinon la console reste bloquée sur « traitement en cours » après la moindre erreur.
    trackActivity(isWrite, -1);
  }
}

/**
 * Session expirée, détectée **ici** et nulle part ailleurs.
 *
 * La console est derrière Easy Auth : on ne peut pas y entrer sans être authentifié, donc il n'y a
 * pas d'écran de connexion à construire. Le seul cas réel est le cookie qui expire pendant que
 * l'onglet reste ouvert — à partir de là chaque appel prend un 401. Traité écran par écran, ça
 * s'affiche en « 401 » dans une ligne rouge : l'utilisateur ne peut pas deviner qu'il doit se
 * reconnecter. Une seule détection dans la couche d'appel couvre les quinze écrans, et le
 * seizième.
 */
const sessionListeners = new Set<() => void>();
let sessionExpired = false;

export function onSessionExpired(listener: () => void): () => void {
  sessionListeners.add(listener);
  if (sessionExpired) {
    listener();
  }
  return () => sessionListeners.delete(listener);
}

/** Renvoie l'utilisateur à Entra puis le ramène sur la console. Endpoint de plateforme. */
export const signInUrl = "/.auth/login/aad?post_login_redirect_uri=/";

/**
 * Déconnexion : endpoint de plateforme, jamais du code applicatif. Vider un état local
 * laisserait le cookie Easy Auth intact, donc reconnecterait silencieusement au rechargement —
 * l'utilisateur croirait s'être déconnecté sans l'être.
 */
export const signOutUrl = "/.auth/logout?post_logout_redirect_uri=/start.html";

async function send<T>(method: string, url: string, body?: unknown): Promise<T> {
  const response = await fetch(url, {
    method,
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (response.status === 401 && !sessionExpired) {
    sessionExpired = true;
    sessionListeners.forEach((listener) => listener());
  }
  if (!response.ok) {
    let detail = `${response.status}`;
    try {
      const json = await response.json();
      detail = json.error ?? json.detail ?? JSON.stringify(json);
    } catch {
      /* keep the status code */
    }
    throw new Error(detail);
  }
  return (response.status === 204 ? undefined : await response.json()) as T;
}

export const api = {
  me: () => request<Me>("GET", "/api/me"),
  esns: () => request<EsnSummary[]>("GET", "/api/esns"),
  createEsn: (payload: { name: string; entraTenantId?: string; namingConventionsJson?: string }) =>
    request<unknown>("POST", "/api/esn", payload),
  updateEsn: (id: string, payload: { name: string; entraTenantId?: string; namingConventionsJson?: string }) =>
    request<unknown>("PUT", `/api/esns/${id}`, payload),
  esnIdentities: (id: string) => request<EsnIdentityRow[]>("GET", `/api/esn/${id}/identities`),
  mapEsnIdentity: (id: string, identityId: string, displayName?: string) =>
    request<unknown>("POST", `/api/esn/${id}/identities`, { identityId, displayName }),
  unmapEsnIdentity: (id: string, identityId: string) =>
    request<unknown>("DELETE", `/api/esn/${id}/identities/${encodeURIComponent(identityId)}`),
  esnUsage: (id: string, month: string) =>
    request<EsnUsage>("GET", `/api/esns/${id}/usage?month=${encodeURIComponent(month)}`),
  inviteEsnAdmin: (id: string, email: string) =>
    request<EsnInvite>("POST", `/api/esn/${id}/invite`, { email }),
  tenants: (includeArchived = false) =>
    request<Tenant[]>("GET", `/api/tenants${includeArchived ? "?includeArchived=true" : ""}`),
  archive: (schema: string) => request<unknown>("POST", `/api/tenants/${schema}/archive`),
  unarchive: (schema: string) => request<unknown>("POST", `/api/tenants/${schema}/unarchive`),
  identities: (schema: string) => request<Identity[]>("GET", `/api/tenants/${schema}/identities`),
  mapIdentity: (schema: string, identityId: string) =>
    request<unknown>("POST", `/api/tenants/${schema}/identities`, { identityId }),
  unmapIdentity: (schema: string, identityId: string) =>
    request<unknown>("DELETE", `/api/tenants/${schema}/identities/${encodeURIComponent(identityId)}`),
  createTenant: (payload: {
    schema: string;
    displayName: string;
    defaultPublisher?: string;
    allowedPublishers?: string[];
    envCode?: string;
    dataverseOrgId?: string;
    esnId?: string;
  }) => request<unknown>("POST", "/api/tenants", payload),
  attachTenant: (schema: string, payload: { esnId: string; envCode?: string }) =>
    request<{ connectorPath: string | null }>("PUT", `/api/tenants/${schema}/esn`, payload),
  adoStates: (schema: string) =>
    request<{ ok: boolean; states: string[]; error: string | null }>("GET", `/api/tenants/${schema}/ado/states`),
  adoRepos: (schema: string) =>
    request<{ ok: boolean; repos: AdoRepo[]; error: string | null }>("GET", `/api/tenants/${schema}/ado/repos`),
  profile: (schema: string) => request<Profile>("GET", `/api/tenants/${schema}/profile`),
  updateProfile: (schema: string, payload: { namingConventionsJson?: string; defaultPublisher?: string }) =>
    request<Profile>("PUT", `/api/tenants/${schema}/profile`, payload),
  /**
   * Suspendre une ORGANISATION coupe l'écriture sur tous ses environnements d'un seul geste.
   * Réservé à l'éditeur côté serveur — une organisation ne se réactive pas elle-même.
   */
  setEsnSuspended: (id: string, suspended: boolean) =>
    request<unknown>("POST", `/api/esns/${id}/${suspended ? "suspend" : "resume"}`),
  suspend: (schema: string) => request<unknown>("POST", `/api/tenants/${schema}/suspend`),
  resume: (schema: string) => request<unknown>("POST", `/api/tenants/${schema}/resume`),
  createPublisher: (
    schema: string,
    payload: { uniqueName: string; friendlyName?: string; prefix: string; optionValuePrefix?: number },
  ) => request<unknown>("POST", `/api/tenants/${schema}/publishers`, payload),
  runs: (schema: string) => request<Run[]>("GET", `/api/tenants/${schema}/runs`),
  locks: (schema: string) => request<Lock[]>("GET", `/api/tenants/${schema}/locks`),
  security: (schema: string, windowMinutes: number) =>
    request<TenantSecurity>("GET", `/api/tenants/${schema}/security?windowMinutes=${windowMinutes}`),
  authDenials: (windowMinutes: number) =>
    request<AuthDenials>("GET", `/api/security/auth-denials?windowMinutes=${windowMinutes}`),
  usage: (schema: string, month: string) =>
    request<UsageRow[]>("GET", `/api/tenants/${schema}/usage?month=${encodeURIComponent(month)}`),
  /**
   * Sans mois : le serveur renvoie **tous** les mois, groupés. C'est ce qui rend la courbe
   * d'évolution possible sans nouvel endpoint — le paramètre était déjà optionnel.
   */
  usageHistory: (schema: string) => request<UsageRow[]>("GET", `/api/tenants/${schema}/usage`),
  usageExportUrl: (schema: string, month: string) =>
    `/api/tenants/${schema}/usage/export?month=${encodeURIComponent(month)}`,
  usageReportUrl: (schema: string, month: string) =>
    `/api/tenants/${schema}/usage/report?month=${encodeURIComponent(month)}`,

  // F-804 — onboarding client : connexions (pointeurs I9), test, éditeurs.
  updateConnections: (schema: string, connections: unknown) =>
    request<unknown>("PUT", `/api/tenants/${schema}/connections`, connections),
  testConnection: (schema: string, target: "dataverse" | "ado") =>
    request<TestResult>("POST", `/api/tenants/${schema}/connections/test`, { target }),
  publishers: (schema: string) => request<Publisher[]>("GET", `/api/tenants/${schema}/publishers`),
  selectPublisher: (schema: string, uniqueName: string) =>
    request<unknown>("PUT", `/api/tenants/${schema}/publishers/default`, { uniqueName }),
};

export interface Publisher {
  uniqueName: string;
  friendlyName: string;
  prefix: string;
  isDataverseDefault: boolean;
}

export interface TestResult {
  ok: boolean;
  error?: string | null;
  organization?: string;
  url?: string;
}
