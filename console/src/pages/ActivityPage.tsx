import { useCallback, useEffect, useState } from "react";
import { api, type AuthDenials, type Lock, type Run, type TenantSecurity, type Tenant } from "../api";
import { useT } from "../i18n";
import { Icon, type IconName } from "../Icon";

const ACTIVE_STATES = new Set(["Analysis", "AwaitingG1", "Implementation", "Quality", "AwaitingG2"]);
const WINDOW_MIN = 1440; // 24 h

type Alert = { level: "danger" | "warn"; text: string };

/**
 * Tuile de synthèse. La couleur porte le **statut** et jamais elle seule : l'icône change en même
 * temps que la teinte, et le chiffre dit la même chose — un écran vu en noir et blanc, ou par un
 * œil qui distingue mal le rouge du vert, reste lisible.
 */
function Kpi(props: { icon: IconName; label: string; value: React.ReactNode; tone?: "ok" | "warn" | "danger" }) {
  const { icon, label, value, tone } = props;

  return (
    <div className={tone ? `kpi ${tone}` : "kpi"}>
      <span className="k-icon"><Icon name={icon} size={19} /></span>
      <div className="k-label">{label}</div>
      <div className="k-value">{value}</div>
    </div>
  );
}

/**
 * Écran « Suivi » : tout ce qui se passe chez un client — alertes, tickets en cours, verrous, et
 * accès refusés. Regroupé en une page parce que c'est une seule question (« que se passe-t-il
 * ici ? ») : la séparer en trois onglets obligeait à balayer trois écrans pour répondre.
 */
export function ActivityPage(props: { tenants: Tenant[]; selected: string; onSelect: (schema: string) => void }) {
  const { tenants, selected, onSelect } = props;
  const { t } = useT();
  const [runs, setRuns] = useState<Run[]>([]);
  const [locks, setLocks] = useState<Lock[]>([]);
  const [security, setSecurity] = useState<TenantSecurity | null>(null);
  const [auth, setAuth] = useState<AuthDenials | null>(null);
  const [error, setError] = useState("");

  const suspended = tenants.find((t) => t.schema === selected)?.isSuspended ?? false;

  const refresh = useCallback(() => {
    setError("");
    api.authDenials(WINDOW_MIN).then(setAuth).catch(() => setAuth(null));
    if (!selected) {
      setRuns([]);
      setLocks([]);
      setSecurity(null);
      return;
    }

    Promise.all([api.runs(selected), api.locks(selected), api.security(selected, WINDOW_MIN)])
      .then(([r, l, s]) => { setRuns(r); setLocks(l); setSecurity(s); })
      .catch((e: Error) => setError(e.message));
  }, [selected]);

  useEffect(refresh, [refresh]);

  const alerts: Alert[] = [];
  if (suspended && (security?.refusalCount ?? 0) > 0) {
    alerts.push({ level: "danger", text: t("act.alertSuspendedWrites") });
  }
  if (security?.spike) {
    alerts.push({ level: "warn", text: t("act.alertWriteSpike", { n: security.refusalCount }) });
  }
  if (auth?.spike) {
    alerts.push({ level: "danger", text: t("act.alertLoginSpike", { n: auth.count }) });
  }

  return (
    <>
      <section className="panel">
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
          <h2>{t("nav.activity")}</h2>
          <form className="inline" onSubmit={(e) => e.preventDefault()}>
            <label className="field">{t("nav.environments")}
              <select value={selected} onChange={(e) => onSelect(e.target.value)}>
                {tenants.map((t) => <option key={t.schema} value={t.schema}>{t.displayName}</option>)}
              </select>
            </label>
            <button className="ghost" type="button" onClick={refresh}>{t("common.refresh")}</button>
          </form>
        </div>

        <div className="kpis" style={{ marginTop: 6 }}>
          <Kpi icon="clock" label={t("act.openTickets")} value={runs.filter((r) => ACTIVE_STATES.has(r.state)).length} />
          {/* Le ton suit la donnée : zéro refus n'a rien d'alarmant, et une tuile orange permanente
              cesse d'attirer l'œil au bout de deux jours. */}
          <Kpi
            icon="shield"
            label={t("act.refusedWrites24")}
            value={security?.refusalCount ?? "—"}
            tone={(security?.refusalCount ?? 0) > 0 ? "warn" : undefined}
          />
          <Kpi
            icon="lock"
            label={t("act.refusedLogins24")}
            value={auth?.count ?? "—"}
            tone={(auth?.count ?? 0) > 0 ? "danger" : undefined}
          />
          <Kpi
            icon={suspended ? "alert" : "check"}
            label={t("act.envState")}
            tone={suspended ? "danger" : "ok"}
            value={suspended ? <span className="badge suspended">{t("common.suspended")}</span> : <span className="badge ok">{t("common.active")}</span>}
          />
        </div>

        {alerts.length === 0
          ? <p className="feedback ok">{t("act.nothing")}</p>
          : alerts.map((a, i) => <p key={i} className={`feedback ${a.level === "danger" ? "error" : "warn"}`}>{a.text}</p>)}
        {error && <p className="feedback error">{error}</p>}
      </section>

      <section className="panel">
        <h2>{t("act.tickets")}</h2>
        <div className="table-wrap">
          <table>
            <thead>
              <tr><th>{t("act.ticket")}</th><th>{t("act.type")}</th><th>{t("common.state")}</th><th>{t("act.fixSolution")}</th><th>{t("act.summary")}</th><th>{t("act.updated")}</th></tr>
            </thead>
            <tbody>
              {runs.map((run) => (
                <tr key={run.id}>
                  <td>{run.workItemId}</td>
                  <td>{run.type}</td>
                  <td>
                    <span className="badge state">{run.state}</span>{" "}
                    {ACTIVE_STATES.has(run.state) && <span className="badge ok">{t("act.inProgress")}</span>}
                  </td>
                  <td>{run.fixSolutionUniqueName ?? "—"}</td>
                  <td>{run.summary ?? "—"}</td>
                  <td>{new Date(run.updatedAtUtc).toLocaleString("fr-FR")}</td>
                </tr>
              ))}
              {runs.length === 0 && <tr><td colSpan={6}><p className="empty">{t("act.noTicket")}</p></td></tr>}
            </tbody>
          </table>
        </div>

        {locks.length > 0 && (
          <>
            <p className="eyebrow" style={{ marginTop: 16 }}>{t("act.locks")}</p>
            <div className="table-wrap">
              <table>
                <thead>
                  <tr><th>{t("act.component")}</th><th>{t("act.type")}</th><th>{t("act.ticket")}</th><th>{t("act.expires")}</th></tr>
                </thead>
                <tbody>
                  {locks.map((lock) => (
                    <tr key={`${lock.componentType}:${lock.componentId}`}>
                      <td>{lock.componentId}</td>
                      <td>{lock.componentType}</td>
                      <td>{lock.workItemId}</td>
                      <td>
                        {new Date(lock.expiresAtUtc).toLocaleString("fr-FR")}{" "}
                        {lock.isExpired && <span className="badge suspended">{t("act.expired")}</span>}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </>
        )}
      </section>

      {((security?.refusals.length ?? 0) > 0 || (auth?.denials.length ?? 0) > 0) && (
        <section className="panel">
          <h2>{t("act.refusals24")}</h2>

          {(security?.refusals.length ?? 0) > 0 && (
            <>
              <p className="eyebrow">{t("act.refusedWrites")}</p>
              <div className="table-wrap">
                <table>
                  <thead><tr><th>{t("act.when")}</th><th>{t("act.operation")}</th><th>{t("act.actor")}</th><th>{t("act.ticket")}</th></tr></thead>
                  <tbody>
                    {(security?.refusals ?? []).map((r, i) => (
                      <tr key={i}>
                        <td>{new Date(r.occurredAtUtc).toLocaleString("fr-FR")}</td>
                        <td className="mono">{r.tool}</td>
                        <td className="mono">{r.actor ?? "—"}</td>
                        <td>{r.workItemId}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </>
          )}

          {(auth?.denials.length ?? 0) > 0 && (
            <>
              <p className="eyebrow" style={{ marginTop: 14 }}>{t("act.refusedLogins")}</p>
              <div className="table-wrap">
                <table>
                  <thead><tr><th>{t("act.when")}</th><th>{t("act.status")}</th><th>{t("act.reason")}</th><th>{t("act.identity")}</th><th>{t("act.targetConnector")}</th></tr></thead>
                  <tbody>
                    {(auth?.denials ?? []).map((d, i) => (
                      <tr key={i}>
                        <td>{new Date(d.occurredAtUtc).toLocaleString("fr-FR")}</td>
                        <td><span className={`badge ${d.status === 401 ? "warn" : "danger"}`}>{d.status}</span></td>
                        <td>{d.reason ?? "—"}</td>
                        <td className="mono">{d.identity ?? d.appId ?? "anonyme"}</td>
                        <td className="mono">{d.path}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </>
          )}
        </section>
      )}
    </>
  );
}
