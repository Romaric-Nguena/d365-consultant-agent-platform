import { useCallback, useEffect, useRef, useState } from "react";
import { api, onActivity, onSessionExpired, signInUrl, signOutUrl, type Me, type Tenant } from "./api";
import { detectLang, LangContext, useT, type Lang, type TranslationKey } from "./i18n";
import { Icon, type IconName } from "./Icon";
import { TenantsPage } from "./pages/TenantsPage";
import { UsagePage } from "./pages/UsagePage";
import { AccessPage } from "./pages/AccessPage";
import { EditorPage } from "./pages/EditorPage";
import { ActivityPage } from "./pages/ActivityPage";

type Tab = "esns" | "clients" | "access" | "activity" | "usage";

// La navigation suit le parcours réel : ESN → clients → accès → suivi → consommation.
// `write` réserve l'onglet aux rôles qui écrivent, `editor` à l'éditeur de la solution ; un
// consultant en lecture seule n'en voit aucun. Le cadrage des données reste imposé côté serveur.
const NAV: { id: Tab; label: TranslationKey; icon: IconName; write?: boolean; editor?: boolean }[] = [
  { id: "esns", label: "nav.organizations", icon: "organizations", editor: true },
  { id: "clients", label: "nav.environments", icon: "environments" },
  { id: "access", label: "nav.access", icon: "access", write: true },
  { id: "activity", label: "nav.activity", icon: "activity" },
  { id: "usage", label: "nav.usage", icon: "usage" },
];

/**
 * Signale que la console travaille. Une **écriture** (le geste que l'utilisateur vient de faire)
 * pose un voile et bloque les clics : il saura que c'est en cours, et ne pourra pas déclencher deux
 * fois la même action. Une **lecture** se contente d'une pastille discrète — recharger un tableau ne
 * justifie pas de lui prendre l'écran.
 */
function ActivityIndicator() {
  const { t } = useT();
  const [state, setState] = useState({ reads: 0, writes: 0 });
  useEffect(() => onActivity(setState), []);

  if (state.writes > 0) {
    return (
      <div className="busy-veil" role="alert" aria-busy="true">
        <div className="busy-card">
          <span className="spinner" aria-hidden="true" />
          {t("common.working")}
        </div>
      </div>
    );
  }

  if (state.reads > 0) {
    return (
      <div className="busy-pill" role="status" aria-live="polite">
        <span className="spinner" aria-hidden="true" />
        {t("common.loading")}
      </div>
    );
  }

  return null;
}

/**
 * Session expirée : le seul moment où la console doit parler de connexion. Elle est derrière Easy
 * Auth, donc on n'y entre jamais déconnecté — mais le cookie peut mourir dans un onglet resté
 * ouvert. L'écran est **bloquant et sans échappatoire** : ce qui reste affiché derrière est périmé,
 * et laisser cliquer dessus ne produirait qu'une suite de 401 muets.
 */
function SessionGate() {
  const { t } = useT();
  const [expired, setExpired] = useState(false);
  useEffect(() => onSessionExpired(() => setExpired(true)), []);

  if (!expired) {
    return null;
  }

  return (
    <div className="busy-veil session-veil" role="alertdialog" aria-modal="true" aria-labelledby="session-title">
      <div className="busy-card session-card">
        <strong id="session-title">{t("session.expiredTitle")}</strong>
        <p>{t("session.expiredBody")}</p>
        <a className="action" href={signInUrl}>{t("session.signInAgain")}</a>
      </div>
    </div>
  );
}

/**
 * Menu compte. Il ne propose pas « se connecter » : on ne peut pas voir cet écran sans l'être, un
 * tel bouton ne s'afficherait donc jamais. La déconnexion est un lien vers l'endpoint de
 * plateforme — pas un bouton qui viderait un état local en laissant le cookie vivant.
 */
function AccountMenu(props: { me: Me | null }) {
  const { me } = props;
  const { t } = useT();
  const [open, setOpen] = useState(false);
  const box = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!open) {
      return;
    }

    const onKey = (e: KeyboardEvent) => e.key === "Escape" && setOpen(false);
    const onClick = (e: MouseEvent) => {
      if (!box.current?.contains(e.target as Node)) {
        setOpen(false);
      }
    };

    window.addEventListener("keydown", onKey);
    window.addEventListener("mousedown", onClick);
    return () => {
      window.removeEventListener("keydown", onKey);
      window.removeEventListener("mousedown", onClick);
    };
  }, [open]);

  const devAuth = me?.authMode === "DevAuth";
  const label = me?.userName ?? me?.userEmail ?? null;
  // Initiales à partir du nom, sinon de l'adresse ; jamais rien d'inventé quand les deux manquent.
  const initials = (label ?? "")
    .split(/[\s.@_-]+/)
    .filter(Boolean)
    .slice(0, 2)
    .map((part) => part[0]!.toUpperCase())
    .join("");

  return (
    <div className="account" ref={box}>
      <button
        className="avatar"
        onClick={() => setOpen((o) => !o)}
        aria-label={t("topbar.account")}
        aria-expanded={open}
        aria-haspopup="menu"
        title={label ?? t("topbar.account")}
      >
        {devAuth || !initials ? <Icon name="user" size={17} /> : initials}
      </button>

      {open && (
        <div className="account-menu" role="menu">
          {devAuth ? (
            <>
              <strong>{t("topbar.noAuth")}</strong>
              <small>{t("topbar.noAuthHint")}</small>
            </>
          ) : (
            <>
              <small>{t("topbar.signedInAs")}</small>
              {me?.userName && <strong>{me.userName}</strong>}
              {me?.userEmail && <small className="mono">{me.userEmail}</small>}
              {!label && <strong>{me?.role ?? "—"}</strong>}
              <hr />
              <a role="menuitem" href={signOutUrl}><Icon name="signOut" size={15} />{t("topbar.signOut")}</a>
            </>
          )}
        </div>
      )}
    </div>
  );
}

function useTheme(): [string, () => void] {
  const [theme, setTheme] = useState<string>(() => localStorage.getItem("ff-theme") ?? "light");
  useEffect(() => {
    document.documentElement.setAttribute("data-theme", theme);
    localStorage.setItem("ff-theme", theme);
  }, [theme]);
  return [theme, () => setTheme((t) => (t === "dark" ? "light" : "dark"))];
}

/**
 * Fournit la langue à toute l'application. Séparé de {@link AppShell} parce que le contexte doit
 * envelopper l'indicateur d'activité autant que les écrans — tous deux appellent `useT`.
 */
export function App() {
  const [lang, setLang] = useState<Lang>(detectLang);

  useEffect(() => {
    localStorage.setItem("ff-lang", lang);
    // `lang` sur <html> : les lecteurs d'écran prononcent correctement, et les navigateurs
    // proposent la traduction à bon escient.
    document.documentElement.lang = lang;
  }, [lang]);

  return (
    <LangContext.Provider value={{ lang, setLang }}>
      <AppShell />
    </LangContext.Provider>
  );
}

function AppShell() {
  const { t, lang, setLang } = useT();
  const [tab, setTab] = useState<Tab>("clients");
  // Tiroir de navigation (tablette et telephone). Sur grand ecran la barre laterale est permanente
  // et cet etat n'a aucun effet — le CSS s'en charge.
  const [navOpen, setNavOpen] = useState(false);
  const [me, setMe] = useState<Me | null>(null);
  const [tenants, setTenants] = useState<Tenant[]>([]);
  const [selected, setSelected] = useState<string>("");
  const [theme, toggleTheme] = useTheme();

  // #82 : les clients archives sont ranges, pas detruits. On peut les revoir, mais ils ne
  // s'imposent pas dans la liste de travail.
  const [showArchived, setShowArchived] = useState(false);

  const refreshTenants = useCallback(async () => {
    const list = await api.tenants(showArchived);
    setTenants(list);
    setSelected((current) => current || list[0]?.schema || "");
  }, [showArchived]);

  useEffect(() => {
    api.me().then(setMe).catch(() => setMe(null));
    refreshTenants().catch(() => setTenants([]));
  }, [refreshTenants]);

  // Echap ferme le tiroir : un panneau qui recouvre l'ecran doit toujours avoir une sortie clavier.
  useEffect(() => {
    if (!navOpen) {
      return;
    }

    const onKey = (e: KeyboardEvent) => e.key === "Escape" && setNavOpen(false);
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [navOpen]);

  const canWrite = me?.canWrite ?? true; // avant chargement, on n'ampute pas l'UI ; le serveur tranche
  const isEditor = me?.isEditor ?? false;
  const mcpBaseUrl = me?.mcpBaseUrl || "";
  const nav = NAV.filter((n) => (!n.write || canWrite) && (!n.editor || isEditor));
  const activeTab = nav.some((n) => n.id === tab) ? tab : "clients";
  const titleKey = nav.find((n) => n.id === activeTab)?.label;

  return (
    <div className="shell">
      <SessionGate />
      <ActivityIndicator />
      <div
        className={`nav-overlay ${navOpen ? "open" : ""}`}
        onClick={() => setNavOpen(false)}
        aria-hidden="true"
      />
      <aside className={`sidebar ${navOpen ? "open" : ""}`}>
        <div className="brand">
          <span className="mark">FF</span>
          <span>
            <b>D365ConsultantAgent</b>
            <small>{t("app.subtitle")}</small>
          </span>
        </div>
        {nav.map((item) => (
          <button
            key={item.id}
            className={`nav-item ${activeTab === item.id ? "active" : ""}`}
            onClick={() => { setTab(item.id); setNavOpen(false); }}
          >
            <Icon name={item.icon} />
            {t(item.label)}
          </button>
        ))}
        <div className="spacer" />
        <div className="foot">{t("footer.environmentCount", { n: tenants.length })}</div>
      </aside>

      <div>
        <header className="topbar">
          <div style={{ display: "flex", alignItems: "center", gap: 10, minWidth: 0 }}>
            <button
              className="nav-toggle"
              onClick={() => setNavOpen((open) => !open)}
              aria-label={t("nav.menu")}
              aria-expanded={navOpen}
              title={t("nav.menu")}
            >
              <Icon name="menu" size={20} />
            </button>
            <h1>{titleKey ? t(titleKey) : ""}</h1>
          </div>
          <div className="ctx">
            {/* Contexte de l'utilisateur : son organisation s'il en a une, sinon son rôle
                (l'éditeur traverse toutes les organisations — lui en afficher « une » n'aurait
                pas de sens). */}
            <span className="esn-pill">{me?.esnName ?? (me?.isEditor ? t("topbar.editor") : me?.role ?? "…")}</span>
            <select
              className="lang-select"
              value={lang}
              onChange={(e) => setLang(e.target.value as Lang)}
              aria-label={t("topbar.language")}
              title={t("topbar.language")}
            >
              <option value="fr">FR</option>
              <option value="en">EN</option>
            </select>
            <button
              className="theme-toggle"
              onClick={toggleTheme}
              aria-label={t("topbar.theme")}
              title={t("topbar.theme")}
            >
              <Icon name={theme === "dark" ? "sun" : "moon"} />
            </button>
            <AccountMenu me={me} />
          </div>
        </header>

        <main>
          {activeTab === "esns" && <EditorPage tenants={tenants} mcpBaseUrl={mcpBaseUrl} />}
          {activeTab === "clients" && (
            <TenantsPage
              showArchived={showArchived}
              onShowArchivedChange={setShowArchived}
              tenants={tenants}
              onChanged={refreshTenants}
              selected={selected}
              onSelect={setSelected}
              canWrite={canWrite}
              mcpBaseUrl={mcpBaseUrl}
              isEditor={isEditor}
            />
          )}
          {activeTab === "access" && (
            <AccessPage tenants={tenants} selected={selected} onSelect={setSelected} canWrite={canWrite} mcpBaseUrl={mcpBaseUrl} />
          )}
          {activeTab === "activity" && <ActivityPage tenants={tenants} selected={selected} onSelect={setSelected} />}
          {activeTab === "usage" && <UsagePage tenants={tenants} selected={selected} onSelect={setSelected} />}
        </main>
      </div>
    </div>
  );
}
