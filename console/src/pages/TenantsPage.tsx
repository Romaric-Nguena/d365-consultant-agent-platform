import { useEffect, useState } from "react";
import { api, type EsnSummary, type Profile, type Tenant } from "../api";
import { useT } from "../i18n";
import { OnboardingWizard } from "./OnboardingWizard";
import { ClientDetail } from "./ClientDetail";

export function TenantsPage(props: {
  tenants: Tenant[];
  selected: string;
  onSelect: (schema: string) => void;
  onChanged: () => Promise<void>;
  canWrite: boolean;
  mcpBaseUrl: string;
  isEditor: boolean;
  showArchived: boolean;
  onShowArchivedChange: (value: boolean) => void;
}) {
  const { tenants, selected, onSelect, onChanged, canWrite, mcpBaseUrl, isEditor } = props;
  const { showArchived, onShowArchivedChange } = props;
  const { t } = useT();
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);
  const [profile, setProfile] = useState<Profile | null>(null);
  const [conventions, setConventions] = useState("");
  const [onboarding, setOnboarding] = useState(false);

  // Réparation d'un client sans ESN (donc sans connecteur) : l'éditeur le rattache ici.
  const [esns, setEsns] = useState<EsnSummary[]>([]);
  useEffect(() => {
    if (isEditor) {
      api.esns().then(setEsns).catch(() => setEsns([]));
    }
  }, [isEditor]);


  useEffect(() => {
    setProfile(null);
    if (!selected) return;
    api.profile(selected)
      .then((p) => {
        setProfile(p);
        setConventions(p.namingConventionsJson ?? "");
      })
      .catch(() => setProfile(null));
  }, [selected, tenants]);

  const selectedTenant = tenants.find((t) => t.schema === selected) ?? null;

  const report = (promise: Promise<unknown>, okText: string) =>
    promise
      .then(async () => {
        setFeedback({ ok: true, text: okText });
        await onChanged();
      })
      .catch((error: Error) => setFeedback({ ok: false, text: error.message }));

  return (
    <>
      {onboarding && canWrite && (
        <OnboardingWizard
          mcpBaseUrl={mcpBaseUrl}
          isEditor={isEditor}
          onCancel={() => setOnboarding(false)}
          onDone={() => {
            setOnboarding(false);
            setFeedback({ ok: true, text: t("env.onboarded") });
            void onChanged();
          }}
        />
      )}

      <section className="panel">
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
          <h2>{t("env.title")}</h2>
          {/* #82 : les archives ne s'imposent pas, mais elles restent a un clic — rien n'a ete
              detruit, et il faut pouvoir le verifier. */}
          <label style={{ marginLeft: "auto", marginRight: "1rem", fontSize: "0.85rem" }}>
            <input
              type="checkbox"
              checked={showArchived}
              onChange={(e) => onShowArchivedChange(e.target.checked)}
            />{" "}
            {t("env.showArchived")}
          </label>
          {canWrite && !onboarding && (
            <button className="action" onClick={() => { setFeedback(null); setOnboarding(true); }}>
              {t("env.onboard")}
            </button>
          )}
        </div>

        <div className="table-wrap">
          <table>
            <thead>
              <tr><th>{t("env.column.name")}</th><th>{t("env.column.connector")}</th><th>{t("env.column.created")}</th><th>{t("common.state")}</th><th></th></tr>
            </thead>
            <tbody>
              {tenants.map((tenant) => (
                <tr key={tenant.schema} className={tenant.schema === selected ? "selected" : undefined}>
                  <td>
                    <button className="ghost" onClick={() => onSelect(tenant.schema)}>{tenant.displayName}</button>
                  </td>
                  <td className="mono">
                    {tenant.connectorPath ?? (isEditor && esns.length > 0 ? (
                      <select
                        defaultValue=""
                        onChange={(e) => e.target.value && void report(
                          api.attachTenant(tenant.schema, { esnId: e.target.value }),
                          t("env.attached", { name: tenant.displayName }),
                        )}
                      >
                        <option value="">{t("env.attachTo")}</option>
                        {esns.map((esn) => <option key={esn.id} value={esn.id}>{esn.name} (n°{esn.shortId})</option>)}
                      </select>
                    ) : "—")}
                  </td>
                  <td>{new Date(tenant.createdAtUtc).toLocaleDateString("fr-FR")}</td>
                  <td>
                    {/* Trois etats, et non deux : un client archive ressemblait a un actif tant
                        qu'on n'ouvrait pas sa fiche. */}
                    {tenant.archivedAtUtc
                      ? <span className="badge neutral" title={new Date(tenant.archivedAtUtc).toLocaleDateString("fr-FR")}>
                          {t("common.archived")}
                        </span>
                      : tenant.isSuspended
                        ? <span className="badge suspended">{t("common.suspended")}</span>
                        : <span className="badge ok">{t("common.active")}</span>}
                  </td>
                  <td>
                    {!canWrite ? null : tenant.archivedAtUtc ? (
                      <button className="ghost" onClick={() => void report(api.unarchive(tenant.schema), t("env.unarchived"))}>
                        {t("common.unarchive")}
                      </button>
                    ) : (
                      <>
                        {tenant.isSuspended ? (
                          <button className="ghost" onClick={() => void report(api.resume(tenant.schema), t("env.resumed"))}>
                            {t("common.resume")}
                          </button>
                        ) : (
                          <button className="ghost" onClick={() => void report(api.suspend(tenant.schema), t("env.suspended"))}>
                            {t("common.suspend")}
                          </button>
                        )}
                        {" "}
                        <button className="ghost" onClick={() => void report(api.archive(tenant.schema), t("env.archived"))}>
                          {t("common.archive")}
                        </button>
                      </>
                    )}
                  </td>
                </tr>
              ))}
              {tenants.length === 0 && (
                <tr><td colSpan={5}><p className="empty">{t("env.empty")}</p></td></tr>
              )}
            </tbody>
          </table>
        </div>
        {feedback && <p className={`feedback ${feedback.ok ? "ok" : "error"}`}>{feedback.text}</p>}
      </section>

      {selectedTenant && (
        <ClientDetail
          tenant={selectedTenant}
          canWrite={canWrite}
          mcpBaseUrl={mcpBaseUrl}
          onChanged={onChanged}
        />
      )}

      {profile && canWrite && (
        <section className="panel">
          <details>
            <summary className="eyebrow" style={{ cursor: "pointer" }}>{t("env.conventions")}</summary>
            <p className="empty">
              {t("env.conventionsHint")}{" "}
              <span className="mono">{`{"columnPatterns":{"integer":"^[a-z0-9]*int$"}}`}</span>
            </p>
            <label className="field">
              <textarea value={conventions} onChange={(e) => setConventions(e.target.value)} spellCheck={false} />
            </label>
            <button
              className="action secondary"
              onClick={() => void report(
                api.updateProfile(selected, { namingConventionsJson: conventions || undefined }),
                t("env.saved"),
              )}
            >
              {t("common.save")}
            </button>
          </details>
        </section>
      )}
    </>
  );
}
