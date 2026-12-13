import { useState } from "react";
import { useEffect } from "react";
import { api, type AdoRepo, type SourceRepo, type EsnSummary, type Publisher, type TestResult } from "../api";
import { useT } from "../i18n";
import { Icon } from "../Icon";

const STEP_KEYS = ["wiz.step.environment", "wiz.step.connections", "wiz.step.test", "wiz.step.publisher", "wiz.step.done"] as const;

type DvForm = { url: string; clientId: string; tenantId: string; secretRef: string };
type AdoForm = { orgUrl: string; project: string; repo: string; patSecretRef: string; targetBranch: string; deliveryState: string };

/**
 * Assistant d'onboarding d'un client : identité du client et code d'environnement → connexions
 * Dataverse et Azure DevOps (**noms de secrets** uniquement, jamais de valeur — invariant I9) →
 * test des deux connexions → éditeur Dataverse → URL du connecteur MCP.
 */
export function OnboardingWizard(props: { onDone: () => void; onCancel: () => void; mcpBaseUrl: string; isEditor: boolean }) {
  const { onDone, onCancel, mcpBaseUrl, isEditor } = props;
  const { t } = useT();
  const [step, setStep] = useState(0);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const [schema, setSchema] = useState("");
  const [displayName, setDisplayName] = useState("");
  const [envCode, setEnvCode] = useState("");
  const [dataverseOrgId, setDataverseOrgId] = useState("");
  const [connectorPath, setConnectorPath] = useState<string | null>(null);
  // L'éditeur gère plusieurs ESN : il doit dire laquelle, sinon le client naît orphelin (sans connecteur).
  const [esns, setEsns] = useState<EsnSummary[]>([]);
  const [esnId, setEsnId] = useState("");
  useEffect(() => {
    if (isEditor) {
      api.esns().then((list) => { setEsns(list); setEsnId((c) => c || list[0]?.id || ""); }).catch(() => setEsns([]));
    }
  }, [isEditor]);
  const [dv, setDv] = useState<DvForm>({ url: "", clientId: "", tenantId: "", secretRef: "" });
  const [ado, setAdo] = useState<AdoForm>({ orgUrl: "", project: "", repo: "", patSecretRef: "", targetBranch: "", deliveryState: "" });
  // F-707 : dépôts de code source à indexer. Proposés APRÈS le test de connexion — c'est le seul
  // moment où le catalogue réel du projet est interrogeable, et une saisie libre nous a déjà coûté
  // une livraison (l'état « Resolved » du ticket 171).
  const [repos, setRepos] = useState<AdoRepo[]>([]);
  const [sourceRepos, setSourceRepos] = useState<SourceRepo[]>([]);
  const [tests, setTests] = useState<{ dv?: TestResult; ado?: TestResult }>({});
  const [publishers, setPublishers] = useState<Publisher[]>([]);
  const [chosenPublisher, setChosenPublisher] = useState("");
  const [newPub, setNewPub] = useState({ uniqueName: "", prefix: "", optionValuePrefix: "" });

  const guard = async (fn: () => Promise<void>) => {
    setBusy(true);
    setError(null);
    try {
      await fn();
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  const createClient = () =>
    guard(async () => {
      await api.createTenant({
        schema,
        displayName,
        envCode: envCode.trim() || undefined,
        dataverseOrgId: dataverseOrgId.trim() || undefined,
        esnId: isEditor ? esnId : undefined,
      });
      setStep(1);
    });

  const saveConnections = () =>
    guard(async () => {
      await api.updateConnections(schema, {
        dataverse: { url: dv.url, authMode: "ClientSecret", clientId: dv.clientId, tenantId: dv.tenantId, secretRef: dv.secretRef },
        ado: {
          orgUrl: ado.orgUrl, project: ado.project, repo: ado.repo, patSecretRef: ado.patSecretRef,
          // Propres au process ADO du client : « Resolved » n'existe pas partout (process Basic).
          targetBranch: ado.targetBranch.trim() || undefined,
          deliveryState: ado.deliveryState.trim() || undefined,
        },
      });
      setStep(2);
    });

  const runTests = () =>
    guard(async () => {
      const [dvRes, adoRes] = await Promise.all([api.testConnection(schema, "dataverse"), api.testConnection(schema, "ado")]);
      setTests({ dv: dvRes, ado: adoRes });
      if (adoRes.ok) {
        const catalogue = await api.adoRepos(schema);
        setRepos(catalogue.repos ?? []);
        // Pré-cocher le dépôt de livraison : c'est le même que celui des sources chez beaucoup de
        // clients, et le décocher est plus rapide que de le chercher.
        const livraison = (catalogue.repos ?? []).find((r) => r.name === ado.repo);
        setSourceRepos(livraison ? [{ repo: livraison.name, branch: livraison.defaultBranch ?? "main" }] : []);
      }
    });

  const loadPublishers = () =>
    guard(async () => {
      // La sélection de dépôts est enregistrée ici plutôt qu'à l'étape connexions : elle n'est
      // connue qu'après le test, puisque c'est lui qui donne accès au catalogue du projet.
      await api.updateConnections(schema, {
        dataverse: { url: dv.url, authMode: "ClientSecret", clientId: dv.clientId, tenantId: dv.tenantId, secretRef: dv.secretRef },
        ado: {
          orgUrl: ado.orgUrl, project: ado.project, repo: ado.repo, patSecretRef: ado.patSecretRef,
          targetBranch: ado.targetBranch.trim() || undefined,
          deliveryState: ado.deliveryState.trim() || undefined,
          sourceRepos: sourceRepos.length > 0 ? sourceRepos : undefined,
        },
      });
      setPublishers(await api.publishers(schema));
      setStep(3);
    });

  // Fin de parcours : l'URL de connecteur réelle vient du serveur (ID court d'ESN + code d'env).
  const finish = async () => {
    const list = await api.tenants();
    setConnectorPath(list.find((t) => t.schema === schema)?.connectorPath ?? null);
    setStep(4);
  };

  const selectExisting = () =>
    guard(async () => {
      await api.selectPublisher(schema, chosenPublisher);
      await finish();
    });

  const createPublisher = () =>
    guard(async () => {
      await api.createPublisher(schema, {
        uniqueName: newPub.uniqueName,
        prefix: newPub.prefix,
        friendlyName: newPub.uniqueName,
        optionValuePrefix: newPub.optionValuePrefix ? Number(newPub.optionValuePrefix) : undefined,
      });
      await finish();
    });

  const bothTestsOk = tests.dv?.ok && tests.ado?.ok;

  return (
    <section className="panel">
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", marginBottom: 4 }}>
        <h2>{t("wiz.title")}</h2>
        <button className="ghost" onClick={onCancel}>{t("common.cancel")}</button>
      </div>

      <div className="stepper">
        {STEP_KEYS.map((key, i) => (
          <span key={key} className={`step ${i === step ? "current" : i < step ? "done" : ""}`}>
            <span className="n">{i < step ? "✓" : i + 1}</span>
            {t(key)}
          </span>
        ))}
      </div>

      {step === 0 && (
        <form onSubmit={(e) => { e.preventDefault(); void createClient(); }}>
          {isEditor && (
            <label className="field" style={{ marginBottom: 8 }}>{t("wiz.attachToOrg")}
              <select value={esnId} onChange={(e) => setEsnId(e.target.value)} required>
                {esns.length === 0 && <option value="">{t("wiz.noOrgYet")}</option>}
                {esns.map((e) => <option key={e.id} value={e.id}>{e.name} (n°{e.shortId})</option>)}
              </select>
            </label>
          )}
          <div className="inline">
            <label className="field grow">{t("wiz.envName")}
              <input value={displayName} onChange={(e) => setDisplayName(e.target.value)} placeholder="ACME" required />
            </label>
            <label className="field">{t("common.identifier")}
              <input value={schema} onChange={(e) => setSchema(e.target.value)} placeholder="acme" required />
            </label>
            <label className="field">{t("wiz.envCode")}
              <input value={envCode} onChange={(e) => setEnvCode(e.target.value)} placeholder="prod" />
            </label>
          </div>
          <p className="empty">{t("wiz.envCodeHint", { examples: "prod, recette" })}</p>
          <button className="action" type="submit" style={{ marginTop: 6 }} disabled={busy || (isEditor && !esnId)}>{t("wiz.create")}</button>
        </form>
      )}

      {step === 1 && (
        <>
          <section className="form-section">
            <h3><Icon name="environments" size={16} />{t("conn.dataverse")}</h3>
          <div className="inline">
            <label className="field grow">{t("wiz.dataverseUrl")}
              <input value={dv.url} onChange={(e) => setDv({ ...dv, url: e.target.value })} placeholder="https://org.crm4.dynamics.com" />
            </label>
            <label className="field">{t("conn.clientId")}
              <input value={dv.clientId} onChange={(e) => setDv({ ...dv, clientId: e.target.value })} placeholder="00000000-…" />
            </label>
            <label className="field">{t("conn.tenantId")}
              <input value={dv.tenantId} onChange={(e) => setDv({ ...dv, tenantId: e.target.value })} placeholder="00000000-…" />
            </label>
          </div>
          <div className="inline" style={{ marginTop: 8 }}>
            <label className="field grow">{t("wiz.vaultSecretName")}
              <input value={dv.secretRef} onChange={(e) => setDv({ ...dv, secretRef: e.target.value })} placeholder="Dataverse:AcmeSecret" />
            </label>
            <label className="field grow">{t("wiz.orgId")}
              <input value={dataverseOrgId} onChange={(e) => setDataverseOrgId(e.target.value)} placeholder="00000000-0000-0000-0000-000000000000" />
            </label>
          </div>
          </section>

          <section className="form-section">
            <h3><Icon name="report" size={16} />{t("conn.ado")}</h3>
          <div className="inline">
            <label className="field grow">{t("conn.org")}
              <input value={ado.orgUrl} onChange={(e) => setAdo({ ...ado, orgUrl: e.target.value })} placeholder="https://dev.azure.com/acme" />
            </label>
            <label className="field">{t("conn.project")}
              <input value={ado.project} onChange={(e) => setAdo({ ...ado, project: e.target.value })} placeholder="TMA" />
            </label>
            <label className="field">{t("conn.repo")}
              <input value={ado.repo} onChange={(e) => setAdo({ ...ado, repo: e.target.value })} placeholder="customizations" />
            </label>
            <label className="field">{t("conn.patName")}
              <input value={ado.patSecretRef} onChange={(e) => setAdo({ ...ado, patSecretRef: e.target.value })} placeholder="Ado:AcmePat" />
            </label>
          </div>
          <div className="inline" style={{ marginTop: 8 }}>
            <label className="field">{t("conn.targetBranch")}
              <input value={ado.targetBranch} onChange={(e) => setAdo({ ...ado, targetBranch: e.target.value })} placeholder="main" />
            </label>
            <label className="field grow">{t("conn.deliveryState")}
              <input value={ado.deliveryState} onChange={(e) => setAdo({ ...ado, deliveryState: e.target.value })} placeholder={t("env.deliveryStatePlaceholder")} />
            </label>
          </div>
          <p className="form-note">{t("wiz.processHint", { basic: "Done", agile: "Resolved" })}</p>
          </section>

          <p className="form-note">{t("wiz.secretsHint", { name: t("common.name") })}</p>
          <button className="action" style={{ marginTop: 12 }} onClick={() => void saveConnections()} disabled={busy}>{t("wiz.saveConnections")}</button>
        </>
      )}

      {step === 2 && (
        <>
          <p className="empty">{t("wiz.testIntro")}</p>
          <button className="action" onClick={() => void runTests()} disabled={busy}>{busy ? t("conn.testing") : t("conn.test")}</button>
          {(tests.dv || tests.ado) && (
            <div className="kpis" style={{ marginTop: 14 }}>
              <TestTile label="Dataverse" result={tests.dv} extra={tests.dv?.organization} />
              <TestTile label="Azure DevOps" result={tests.ado} />
            </div>
          )}
          {bothTestsOk && repos.length > 0 && (
            <>
              <p className="eyebrow" style={{ marginTop: 18 }}>{t("wiz.sourceRepos")}</p>
              <p className="empty">{t("wiz.sourceReposHint", { code: t("wiz.sourceCode") })}</p>
              <div className="table-wrap">
                <table>
                  <thead><tr><th>{t("src.repo")}</th><th>{t("wiz.branch")}</th><th style={{ width: 90 }}>{t("wiz.index")}</th></tr></thead>
                  <tbody>
                    {repos.map((r) => {
                      const retenu = sourceRepos.find((s) => s.repo === r.name);
                      return (
                        <tr key={r.name}>
                          <td>{r.name}{r.name === ado.repo && <span className="badge neutral" style={{ marginLeft: 8 }}>{t("src.delivery")}</span>}</td>
                          <td>
                            <input
                              value={retenu?.branch ?? r.defaultBranch ?? "main"}
                              disabled={!retenu}
                              onChange={(e) => setSourceRepos(sourceRepos.map((s) => s.repo === r.name ? { ...s, branch: e.target.value } : s))}
                            />
                          </td>
                          <td>
                            <input
                              type="checkbox"
                              style={{ width: 18 }}
                              checked={retenu !== undefined}
                              onChange={(e) => setSourceRepos(e.target.checked
                                ? [...sourceRepos, { repo: r.name, branch: r.defaultBranch ?? "main" }]
                                : sourceRepos.filter((s) => s.repo !== r.name))}
                            />
                          </td>
                        </tr>
                      );
                    })}
                  </tbody>
                </table>
              </div>
            </>
          )}
          {bothTestsOk && (
            <button className="action" style={{ marginTop: 14 }} onClick={() => void loadPublishers()} disabled={busy}>{t("wiz.toPublisher")}</button>
          )}
        </>
      )}

      {step === 3 && (
        <>
          <p className="empty">{t("wiz.publisherHint")}</p>
          <div className="inline">
            <label className="field grow">{t("wiz.existingPublisher")}
              <select value={chosenPublisher} onChange={(e) => setChosenPublisher(e.target.value)}>
                <option value="">{t("conn.select")}</option>
                {publishers.map((p) => (
                  <option key={p.uniqueName} value={p.uniqueName}>{p.friendlyName} ({p.prefix})</option>
                ))}
              </select>
            </label>
            <button className="action" onClick={() => void selectExisting()} disabled={busy || !chosenPublisher}>{t("wiz.useThisPublisher")}</button>
          </div>
          <p className="eyebrow" style={{ marginTop: 12 }}>{t("wiz.orCreatePublisher")}</p>
          <div className="inline">
            <label className="field">{t("common.name")}
              <input value={newPub.uniqueName} onChange={(e) => setNewPub({ ...newPub, uniqueName: e.target.value })} placeholder="acmepub" />
            </label>
            <label className="field">{t("wiz.publisherPrefix")}
              <input value={newPub.prefix} onChange={(e) => setNewPub({ ...newPub, prefix: e.target.value })} placeholder="acm" />
            </label>
            <label className="field">{t("wiz.optionSetPrefix")}
              <input value={newPub.optionValuePrefix} onChange={(e) => setNewPub({ ...newPub, optionValuePrefix: e.target.value })} placeholder="12345" />
            </label>
            <button className="action secondary" onClick={() => void createPublisher()} disabled={busy || !newPub.uniqueName || !newPub.prefix}>{t("wiz.createPublisher")}</button>
          </div>
        </>
      )}

      {step === 4 && (
        <>
          <div className="feedback ok">{t("wiz.done", { name: displayName })}</div>
          <p className="eyebrow" style={{ marginTop: 14 }}>{t("wiz.connectorForConsultant")}</p>
          {connectorPath ? (
            <p className="mono" style={{ fontSize: 13, background: "var(--surface-2)", border: "1px solid var(--line)", borderRadius: 8, padding: "10px 12px", wordBreak: "break-all" }}>
              {mcpBaseUrl}{connectorPath}
            </p>
          ) : (
            <p className="empty">{t("wiz.notAttached")}</p>
          )}
          <p className="empty">{t("wiz.lastStep")}</p>
          <button className="action" style={{ marginTop: 8 }} onClick={onDone}>{t("wiz.finish")}</button>
        </>
      )}

      {error && <p className="feedback error">{error}</p>}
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
