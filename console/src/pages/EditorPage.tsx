import { useEffect, useMemo, useState } from "react";
import { api, type EsnInvite, type EsnSummary, type EsnUsage, type Tenant } from "../api";
import { EsnDetail } from "./EsnDetail";
import { useT } from "../i18n";

const currentMonth = () => new Date().toISOString().slice(0, 7);

/**
 * F-803 — console Éditeur (D365ConsultantAgent.Admin) : annuaire des ESN. Liste + fiche (annuaire Entra,
 * nombre de clients, état de configuration), assistant d'onboarding d'une ESN, et usage agrégé
 * par ESN (facturation, somme sur ses clients). Réservé à l'éditeur — la nav ne l'affiche qu'à lui.
 */
export function EditorPage(props: { tenants: Tenant[]; mcpBaseUrl: string }) {
  const { tenants, mcpBaseUrl } = props;
  const { t } = useT();
  const [esns, setEsns] = useState<EsnSummary[]>([]);
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);
  const [onboarding, setOnboarding] = useState(false);
  const [selected, setSelected] = useState("");

  const refresh = () => api.esns().then(setEsns).catch((e: Error) => setFeedback({ ok: false, text: e.message }));
  useEffect(() => { void refresh(); }, []);

  // L'ESN affichée est relue depuis la liste rafraîchie, pas figée à la sélection : après un
  // enregistrement la fiche montre ce qui est réellement en base.
  const selectedEsn = esns.find((e) => e.id === selected) ?? null;

  return (
    <>
      {onboarding && (
        <EsnWizard
          onCancel={() => setOnboarding(false)}
          onDone={(name) => {
            setOnboarding(false);
            setFeedback({ ok: true, text: t("org.created", { name }) });
            void refresh();
          }}
        />
      )}

      <section className="panel">
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
          <h2>{t("org.title")}</h2>
          {!onboarding && (
            <button className="action" onClick={() => { setFeedback(null); setOnboarding(true); }}>
              {t("org.onboard")}
            </button>
          )}
        </div>

        <div className="table-wrap">
          <table>
            <thead>
              <tr><th>{t("org.column.name")}</th><th>{t("org.column.number")}</th><th>{t("org.column.environments")}</th><th>{t("org.column.status")}</th><th>{t("org.column.isolation")}</th><th>{t("common.since")}</th></tr>
            </thead>
            <tbody>
              {esns.map((e) => (
                <tr key={e.id} className={e.id === selected ? "selected" : undefined}>
                  <td><button className="ghost" onClick={() => setSelected(e.id)}><strong>{e.name}</strong></button></td>
                  {/* Le numéro court est ce qui apparaît dans l'URL des connecteurs de ses clients. */}
                  <td className="mono">{e.shortId}</td>
                  <td className="num">{e.clientCount}</td>
                  {/* Une organisation suspendue doit se voir depuis l'annuaire : sinon il faut ouvrir
                      chaque fiche pour savoir laquelle a l'ecriture coupee. */}
                  <td>
                    {e.isSuspended
                      ? <span className="badge suspended">{t("common.suspended")}</span>
                      : <span className="badge ok">{t("common.active")}</span>}
                  </td>
                  <td>
                    {e.isolation === "isolated"
                      ? <span className="badge ok">{t("org.isolated")}</span>
                      : <span className="badge neutral">{t("org.shared")}</span>}
                  </td>
                  <td>{new Date(e.createdAtUtc).toLocaleDateString("fr-FR")}</td>
                </tr>
              ))}
              {esns.length === 0 && (
                <tr><td colSpan={6}><p className="empty">{t("org.empty")}</p></td></tr>
              )}
            </tbody>
          </table>
        </div>
        {feedback && <p className={`feedback ${feedback.ok ? "ok" : "error"}`}>{feedback.text}</p>}
      </section>

      {selectedEsn && (
        <EsnDetail
          esn={selectedEsn}
          tenants={tenants}
          mcpBaseUrl={mcpBaseUrl}
          onChanged={async () => { await refresh(); }}
        />
      )}

      <InviteAdminPanel esns={esns} />

      <EsnUsagePanel esns={esns} />
    </>
  );
}

/**
 * F-1006 (option A) — créer l'accès console de l'admin d'une ESN : la console l'invite (Graph,
 * identité managée) puis le rattache aussitôt à son ESN. En mode manuel (droit Graph non accordé),
 * elle affiche la marche à suivre au lieu d'inviter.
 */
function InviteAdminPanel(props: { esns: EsnSummary[] }) {
  const { esns } = props;
  const { t } = useT();
  const [esnId, setEsnId] = useState("");
  const [email, setEmail] = useState("");
  const [busy, setBusy] = useState(false);
  const [result, setResult] = useState<EsnInvite | null>(null);
  const [error, setError] = useState("");

  const selected = esnId || esns[0]?.id || "";

  const invite = async () => {
    setBusy(true);
    setError("");
    setResult(null);
    try {
      setResult(await api.inviteEsnAdmin(selected, email.trim()));
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="panel">
      <h2>{t("invite.title")}</h2>
      <p className="empty">{t("invite.hint")}</p>
      <form className="inline" onSubmit={(e) => { e.preventDefault(); void invite(); }}>
        <label className="field">{t("org.column.name")}
          <select value={selected} onChange={(e) => setEsnId(e.target.value)}>
            {esns.map((e) => <option key={e.id} value={e.id}>{e.name} (#{e.shortId})</option>)}
          </select>
        </label>
        <label className="field grow">{t("invite.email")}
          <input type="email" value={email} onChange={(e) => setEmail(e.target.value)} placeholder="admin@esn.example" required />
        </label>
        <button className="action" type="submit" disabled={busy || !selected || !email.trim()}>
          {busy ? t("invite.sending") : t("invite.action")}
        </button>
      </form>

      {result && result.automated && (
        <>
          <p className={`feedback ${result.roleAssigned ? "ok" : "warn"}`}>
            {t("invite.sent", { email })}{" "}
            {result.roleAssigned
              ? t("invite.roleAssigned")
              : t("invite.roleMissing")}
          </p>
          {!result.roleAssigned && result.note && <p className="feedback warn">{result.note}</p>}
          {result.redeemUrl && (
            <p className="empty">
              {t("invite.redeemUrl")} <span className="mono" style={{ wordBreak: "break-all" }}>{result.redeemUrl}</span>
            </p>
          )}
        </>
      )}
      {result && !result.automated && (
        <p className="feedback warn">{result.note}</p>
      )}
      {error && <p className="feedback error">{error}</p>}
    </section>
  );
}

function EsnWizard(props: { onCancel: () => void; onDone: (name: string) => void }) {
  const { onCancel, onDone } = props;
  const { t } = useT();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [name, setName] = useState("");
  const [conventions, setConventions] = useState("");
  const [tid, setTid] = useState("");

  const create = async () => {
    setBusy(true);
    setError(null);
    try {
      await api.createEsn({
        name: name.trim(),
        entraTenantId: tid.trim() || undefined,
        namingConventionsJson: conventions.trim() || undefined,
      });
      onDone(name.trim());
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="panel">
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", marginBottom: 4 }}>
        <h2>{t("org.create")}</h2>
        <button className="ghost" onClick={onCancel}>{t("common.cancel")}</button>
      </div>

      {/* Un seul écran : dans le modèle à annuaire unique, une ESN n'a besoin que d'un nom — son
          numéro court est attribué automatiquement. Le reste est replié en « avancé ». */}
      <form onSubmit={(e) => { e.preventDefault(); void create(); }}>
        <div className="inline">
          <label className="field grow">{t("org.createName")}
            <input value={name} onChange={(e) => setName(e.target.value)} placeholder="Contoso Services" required autoFocus />
          </label>
          <button className="action" type="submit" disabled={busy || !name.trim()}>
            {busy ? t("org.creating") : t("org.createAction")}
          </button>
        </div>
        <p className="empty">{t("org.createHint")}</p>

        <details style={{ marginTop: 6 }}>
          <summary className="eyebrow" style={{ cursor: "pointer" }}>{t("common.advanced")}</summary>
          <label className="field" style={{ marginTop: 8 }}>
            {t("org.conventions")}
            <textarea value={conventions} onChange={(e) => setConventions(e.target.value)} spellCheck={false} placeholder='{"columnPatterns":{"integer":"^[a-z0-9]*int$"}}' />
          </label>
          <label className="field">
            {t("org.entraDirectory")}
            <input value={tid} onChange={(e) => setTid(e.target.value)} placeholder="00000000-0000-0000-0000-000000000000" />
          </label>
        </details>

        {error && <p className="feedback error">{error}</p>}
      </form>
    </section>
  );
}

function EsnUsagePanel(props: { esns: EsnSummary[] }) {
  const { esns } = props;
  const { t } = useT();
  const [esnId, setEsnId] = useState("");
  const [month, setMonth] = useState(currentMonth());
  const [usage, setUsage] = useState<EsnUsage | null>(null);
  const [error, setError] = useState("");

  const selected = useMemo(() => esnId || esns[0]?.id || "", [esnId, esns]);

  useEffect(() => {
    if (!selected) { setUsage(null); return; }
    setError("");
    api.esnUsage(selected, month).then(setUsage).catch((e: Error) => { setError(e.message); setUsage(null); });
  }, [selected, month]);

  return (
    <section className="panel">
      <h2>{t("usage.byOrg")}</h2>
      <form className="inline" onSubmit={(e) => e.preventDefault()}>
        <label className="field">{t("org.column.name")}
          <select value={selected} onChange={(e) => setEsnId(e.target.value)}>
            {esns.map((e) => <option key={e.id} value={e.id}>{e.name}</option>)}
          </select>
        </label>
        <label className="field">{t("common.month")}
          <input type="month" value={month} onChange={(e) => setMonth(e.target.value)} />
        </label>
      </form>
      {error && <p className="feedback error">{error}</p>}

      {usage && (
        <>
          <p className="eyebrow" style={{ marginTop: 10 }}>{t("usage.totalByKind")}</p>
          <div className="table-wrap">
            <table>
              <thead><tr><th>{t("usage.kind")}</th><th>{t("usage.unit")}</th><th>{t("common.calls")}</th><th>{t("common.quantity")}</th></tr></thead>
              <tbody>
                {usage.totals.map((t) => (
                  <tr key={`${t.kind}:${t.unit}`}>
                    <td>{t.kind}</td><td>{t.unit}</td><td className="num">{t.calls}</td><td className="num">{t.quantity}</td>
                  </tr>
                ))}
                {usage.totals.length === 0 && <tr><td colSpan={4}><p className="empty">{t("usage.none")}</p></td></tr>}
              </tbody>
            </table>
          </div>

          <p className="eyebrow" style={{ marginTop: 14 }}>{t("usage.byEnvironment")}</p>
          <div className="table-wrap">
            <table>
              <thead><tr><th>{t("env.column.name")}</th><th>{t("common.identifier")}</th><th>{t("common.calls")}</th><th>{t("common.quantity")}</th></tr></thead>
              <tbody>
                {usage.perClient.map((c) => (
                  <tr key={c.schema}>
                    <td>{c.displayName}</td><td className="mono">{c.schema}</td>
                    <td className="num">{c.calls}</td><td className="num">{c.quantity}</td>
                  </tr>
                ))}
                {usage.perClient.length === 0 && <tr><td colSpan={4}><p className="empty">{t("usage.noEnvironment")}</p></td></tr>}
              </tbody>
            </table>
          </div>
        </>
      )}
    </section>
  );
}
