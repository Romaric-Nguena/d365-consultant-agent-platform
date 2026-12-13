import { useCallback, useEffect, useState } from "react";
import { api, type AdoRepo, type Profile, type Publisher, type SourceRepo, type Tenant, type TestResult } from "../api";
import { useT } from "../i18n";
import { Icon } from "../Icon";

type Dv = { url: string; clientId: string; tenantId: string; secretRef: string; authMode: string };
type Ado = { orgUrl: string; project: string; repo: string; patSecretRef: string; targetBranch: string; deliveryState: string; sourceRepos: SourceRepo[] };

const EMPTY_DV: Dv = { url: "", clientId: "", tenantId: "", secretRef: "", authMode: "ClientSecret" };
const EMPTY_ADO: Ado = { orgUrl: "", project: "", repo: "", patSecretRef: "", targetBranch: "", deliveryState: "", sourceRepos: [] };

/**
 * Fiche d'un client : **tout ce qui a été saisi reste relisible et modifiable**. Sans elle, la
 * console était borgne — on onboardait un client puis plus rien n'était consultable, ce qui rendait
 * impossible de vérifier une connexion, de corriger une faute de frappe ou de reprendre un client
 * configuré par quelqu'un d'autre.
 *
 * Les secrets n'apparaissent jamais : seuls leurs **noms** dans le coffre sont affichés (I9).
 */
export function ClientDetail(props: {
  tenant: Tenant;
  canWrite: boolean;
  mcpBaseUrl: string;
  onChanged: () => Promise<void>;
}) {
  const { tenant, canWrite, mcpBaseUrl, onChanged } = props;
  const { t } = useT();
  const [profile, setProfile] = useState<Profile | null>(null);
  const [dv, setDv] = useState<Dv>(EMPTY_DV);
  const [ado, setAdo] = useState<Ado>(EMPTY_ADO);
  const [publishers, setPublishers] = useState<Publisher[]>([]);
  const [tests, setTests] = useState<{ dv?: TestResult; ado?: TestResult }>({});
  const [states, setStates] = useState<string[]>([]);
  const [statesError, setStatesError] = useState("");
  const [repos, setRepos] = useState<AdoRepo[]>([]);
  const [reposError, setReposError] = useState("");
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback(() => {
    setTests({});
    setFeedback(null);
    // Les états acceptés viennent du process du client : sans eux on ne peut pas empêcher une
    // valeur invalide, on peut seulement la signaler.
    api.adoStates(tenant.schema)
      .then((r) => { setStates(r.states ?? []); setStatesError(r.ok ? "" : r.error ?? "indisponible"); })
      .catch((e: Error) => { setStates([]); setStatesError(e.message); });
    // Les dépôts du projet du client, pour proposer une liste plutôt qu'une saisie libre.
    api.adoRepos(tenant.schema)
      .then((r) => { setRepos(r.repos ?? []); setReposError(r.ok ? "" : r.error ?? "indisponible"); })
      .catch((e: Error) => { setRepos([]); setReposError(e.message); });
    api.profile(tenant.schema)
      .then((p) => {
        setProfile(p);
        try {
          const c = JSON.parse(p.connectionsJson ?? "{}");
          setDv({ ...EMPTY_DV, ...(c.dataverse ?? {}) });
          setAdo({ ...EMPTY_ADO, ...(c.ado ?? {}) });
        } catch {
          setDv(EMPTY_DV);
          setAdo(EMPTY_ADO);
        }
      })
      .catch(() => setProfile(null));
  }, [tenant.schema]);

  useEffect(load, [load]);

  const report = (promise: Promise<unknown>, okText: string) => {
    setBusy(true);
    return promise
      .then(async () => { setFeedback({ ok: true, text: okText }); await onChanged(); load(); })
      .catch((e: Error) => setFeedback({ ok: false, text: e.message }))
      .finally(() => setBusy(false));
  };

  const saveConnections = () => {
    // On réécrit le document complet à partir de ce qui est à l'écran : l'utilisateur voit
    // exactement ce qu'il enregistre.
    const payload = {
      dataverse: { ...dv, url: dv.url.trim(), authMode: dv.authMode || "ClientSecret" },
      ado: {
        ...ado,
        targetBranch: ado.targetBranch.trim() || undefined,
        deliveryState: ado.deliveryState.trim() || undefined,
        sourceRepos: ado.sourceRepos.length > 0 ? ado.sourceRepos : undefined,
      },
    };
    return report(api.updateConnections(tenant.schema, payload), t("conn.saved"));
  };

  const runTests = async () => {
    setBusy(true);
    setFeedback(null);
    try {
      const [d, a] = await Promise.all([
        api.testConnection(tenant.schema, "dataverse"),
        api.testConnection(tenant.schema, "ado"),
      ]);
      setTests({ dv: d, ado: a });
    } catch (e) {
      setFeedback({ ok: false, text: (e as Error).message });
    } finally {
      setBusy(false);
    }
  };

  if (!profile) return null;

  return (
    <section className="panel">
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
        <h2>{tenant.displayName}</h2>
        <button className="ghost" type="button" onClick={load}>{t("common.reload")}</button>
      </div>

      {/* --- Identité et connecteur ------------------------------------------------------- */}
      <dl className="facts">
        <div><dt>{t("common.identifier")}</dt><dd className="mono">{tenant.schema}</dd></div>
        <div>
          <dt>{t("env.connector")}</dt>
          <dd className="mono">{tenant.connectorPath ? `${mcpBaseUrl}${tenant.connectorPath}` : t("env.notAttached")}</dd>
        </div>
        <div>
          <dt>{t("common.state")}</dt>
          <dd>{tenant.isSuspended ? <span className="badge suspended">{t("common.suspended")}</span> : <span className="badge ok">{t("common.active")}</span>}</dd>
        </div>
        <div><dt>{t("env.publisher")}</dt><dd className="mono">{profile.defaultPublisher ?? t("common.none")}</dd></div>
      </dl>

      {/* --- Connexions ------------------------------------------------------------------- */}
      <section className="form-section">
        <h3><Icon name="environments" size={16} />{t("conn.dataverse")}</h3>
      <div className="inline">
        <label className="field grow">{t("conn.url")}
          <input value={dv.url} onChange={(e) => setDv({ ...dv, url: e.target.value })} readOnly={!canWrite} placeholder="https://org.crm4.dynamics.com" />
        </label>
        <label className="field">{t("conn.clientId")}
          <input value={dv.clientId} onChange={(e) => setDv({ ...dv, clientId: e.target.value })} readOnly={!canWrite} />
        </label>
        <label className="field">{t("conn.tenantId")}
          <input value={dv.tenantId} onChange={(e) => setDv({ ...dv, tenantId: e.target.value })} readOnly={!canWrite} />
        </label>
        <label className="field">{t("conn.secretName")}
          <input value={dv.secretRef} onChange={(e) => setDv({ ...dv, secretRef: e.target.value })} readOnly={!canWrite} />
        </label>
      </div>
      </section>

      <section className="form-section">
        <h3><Icon name="report" size={16} />{t("conn.ado")}</h3>
      <div className="inline">
        <label className="field grow">{t("conn.org")}
          <input value={ado.orgUrl} onChange={(e) => setAdo({ ...ado, orgUrl: e.target.value })} readOnly={!canWrite} />
        </label>
        <label className="field">{t("conn.project")}
          <input value={ado.project} onChange={(e) => setAdo({ ...ado, project: e.target.value })} readOnly={!canWrite} />
        </label>
        <label className="field">{t("conn.repo")}
          <input value={ado.repo} onChange={(e) => setAdo({ ...ado, repo: e.target.value })} readOnly={!canWrite} />
        </label>
        <label className="field">{t("conn.patName")}
          <input value={ado.patSecretRef} onChange={(e) => setAdo({ ...ado, patSecretRef: e.target.value })} readOnly={!canWrite} />
        </label>
      </div>
      <div className="inline" style={{ marginTop: 8 }}>
        <label className="field">{t("conn.targetBranch")}
          <input value={ado.targetBranch} onChange={(e) => setAdo({ ...ado, targetBranch: e.target.value })} readOnly={!canWrite} placeholder="main" />
        </label>
        <label className="field grow">{t("conn.deliveryState")}
          {/* Champ libre à l'origine — d'où un « Resolved » (état Agile) saisi sur un projet en
              process Basic, et la livraison rejetée en 400. On n'offre plus que ce que le process
              accepte réellement ; tant qu'on n'a pas pu l'interroger, la saisie reste possible. */}
          {states.length > 0 ? (
            <select value={ado.deliveryState} onChange={(e) => setAdo({ ...ado, deliveryState: e.target.value })} disabled={!canWrite}>
              <option value="">{t("conn.deliveryNoChange")}</option>
              {states.map((s) => <option key={s} value={s}>{s}</option>)}
            </select>
          ) : (
            <input value={ado.deliveryState} onChange={(e) => setAdo({ ...ado, deliveryState: e.target.value })} readOnly={!canWrite} placeholder={t("env.deliveryStatePlaceholder")} />
          )}
        </label>
      </div>
      {states.length === 0 && (
        <p className="feedback warn">{t("conn.deliveryStateUnreadable", { detail: statesError ? ` (${statesError})` : "" })}</p>
      )}
      {states.length > 0 && ado.deliveryState !== "" && !states.includes(ado.deliveryState) && (
        <p className="feedback warn">{t("conn.deliveryStateWarning", { state: ado.deliveryState })}</p>
      )}
      </section>

      {/* --- Dépôts de code source (F-707) ------------------------------------------------- */}
      <section className="form-section">
        <h3><Icon name="access" size={16} />{t("src.title")}</h3>
        <p className="form-note" style={{ marginTop: 0, marginBottom: 12 }}>{t("src.hint")}</p>

      {repos.length > 0 ? (
        <div className="table-wrap">
          <table>
            <thead><tr><th>{t("src.repo")}</th><th>{t("src.branch")}</th><th style={{ width: 90 }}>{t("src.indexed")}</th></tr></thead>
            <tbody>
              {repos.map((r) => {
                const selected = ado.sourceRepos.find((s) => s.repo === r.name);
                return (
                  <tr key={r.name}>
                    <td>{r.name}{r.name === ado.repo && <span className="badge neutral" style={{ marginLeft: 8 }}>{t("src.delivery")}</span>}</td>
                    <td>
                      <input
                        value={selected?.branch ?? r.defaultBranch ?? "main"}
                        disabled={!selected || !canWrite}
                        onChange={(e) => setAdo({
                          ...ado,
                          sourceRepos: ado.sourceRepos.map((s) => s.repo === r.name ? { ...s, branch: e.target.value } : s),
                        })}
                      />
                    </td>
                    <td>
                      <input
                        type="checkbox"
                        style={{ width: 18 }}
                        checked={selected !== undefined}
                        disabled={!canWrite}
                        onChange={(e) => setAdo({
                          ...ado,
                          sourceRepos: e.target.checked
                            // La branche par défaut du dépôt, pas « main » en dur : le tronc d'un
                            // client peut s'appeler autrement.
                            ? [...ado.sourceRepos, { repo: r.name, branch: r.defaultBranch ?? "main" }]
                            : ado.sourceRepos.filter((s) => s.repo !== r.name),
                        })}
                      />
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="feedback warn">{t("src.unreadable", { detail: reposError ? ` (${reposError})` : "" })}</p>
      )}
      </section>

      <p className="form-note">{t("conn.secretsNote")}</p>

      <div className="inline" style={{ marginTop: 10 }}>
        {canWrite && <button className="action" type="button" onClick={() => void saveConnections()} disabled={busy}>{t("conn.save")}</button>}
        <button className="action secondary" type="button" onClick={() => void runTests()} disabled={busy}>
          {busy ? t("conn.testing") : t("conn.test")}
        </button>
        {canWrite && (
          <button className="ghost" type="button" onClick={() => void report(api.publishers(tenant.schema).then(setPublishers), t("conn.publishersLoaded"))} disabled={busy}>
            {t("conn.publishers")}
          </button>
        )}
      </div>

      {(tests.dv || tests.ado) && (
        <div className="kpis" style={{ marginTop: 12 }}>
          <TestTile label="Dataverse" result={tests.dv} extra={tests.dv?.organization} />
          <TestTile label="Azure DevOps" result={tests.ado} />
        </div>
      )}

      {publishers.length > 0 && canWrite && (
        <>
          <p className="eyebrow" style={{ marginTop: 14 }}>{t("conn.publishersOf")}</p>
          <div className="inline">
            <label className="field grow">{t("conn.choosePublisher")}
              <select
                defaultValue={profile.defaultPublisher ?? ""}
                onChange={(e) => e.target.value && void report(
                  api.selectPublisher(tenant.schema, e.target.value),
                  t("conn.publisherChosen", { name: e.target.value }),
                )}
              >
                <option value="">{t("conn.select")}</option>
                {publishers.map((p) => <option key={p.uniqueName} value={p.uniqueName}>{p.friendlyName} ({p.prefix})</option>)}
              </select>
            </label>
          </div>
        </>
      )}

      {feedback && <p className={`feedback ${feedback.ok ? "ok" : "error"}`}>{feedback.text}</p>}
    </section>
  );
}

function TestTile(props: { label: string; result?: TestResult; extra?: string }) {
  const { label, result, extra } = props;
  const { t } = useT();
  return (
    <div className="kpi">
      <div className="k-label">{label}</div>
      {result === undefined
        ? <div className="k-sub">—</div>
        : result.ok
          ? <><div className="k-value" style={{ fontSize: 18, color: "var(--ok)" }}>{t("conn.connected")}</div>{extra && <div className="k-sub">{extra}</div>}</>
          : <><div className="k-value" style={{ fontSize: 18, color: "var(--danger)" }}>{t("conn.failed")}</div><div className="k-sub">{result.error}</div></>}
    </div>
  );
}
