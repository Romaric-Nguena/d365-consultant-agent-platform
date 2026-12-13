import { useCallback, useEffect, useState } from "react";
import { api, type Identity, type Tenant } from "../api";
import { useT } from "../i18n";

/**
 * Écran « Accès » : pour un client donné, l'URL de son connecteur MCP et la liste des personnes
 * (ou connecteurs) autorisés à l'utiliser.
 *
 * Note d'implémentation : le chemin de l'URL **sélectionne** le client ; c'est l'**autorisation**
 * enregistrée ici qui donne le droit d'y accéder (ADR-015). Une URL devinée ne donne donc rien.
 */
export function AccessPage(props: {
  tenants: Tenant[];
  selected: string;
  onSelect: (schema: string) => void;
  canWrite: boolean;
  mcpBaseUrl: string;
}) {
  const { t } = useT();
  const { tenants, selected, onSelect, canWrite, mcpBaseUrl } = props;
  const [identities, setIdentities] = useState<Identity[]>([]);
  const [identityId, setIdentityId] = useState("");
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);

  const refresh = useCallback(() => {
    if (!selected) {
      setIdentities([]);
      return;
    }
    api.identities(selected).then(setIdentities).catch(() => setIdentities([]));
  }, [selected]);

  useEffect(refresh, [refresh]);

  const report = (promise: Promise<unknown>, okText: string) =>
    promise
      .then(() => { setFeedback({ ok: true, text: okText }); refresh(); })
      .catch((e: Error) => setFeedback({ ok: false, text: e.message }));

  const tenant = tenants.find((t) => t.schema === selected) ?? null;

  return (
    <section className="panel">
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
        <h2>{t("access.title")}</h2>
        <form className="inline" onSubmit={(e) => e.preventDefault()}>
          <label className="field">
            {t("nav.environments")}
            <select value={selected} onChange={(e) => onSelect(e.target.value)}>
              {tenants.map((t) => <option key={t.schema} value={t.schema}>{t.displayName}</option>)}
            </select>
          </label>
          <button className="ghost" type="button" onClick={refresh}>{t("common.refresh")}</button>
        </form>
      </div>

      <Connector tenant={tenant} mcpBaseUrl={mcpBaseUrl} />

      <p className="eyebrow" style={{ marginTop: 16 }}>{t("access.who")}</p>
      <p className="empty">{t("access.hint")}</p>

      {canWrite && (
        <form
          className="inline"
          onSubmit={(e) => {
            e.preventDefault();
            void report(
              api.mapIdentity(selected, identityId.trim()),
              t("access.granted", { id: identityId.trim() }),
            );
            setIdentityId("");
          }}
        >
          <label className="field grow">
            {t("access.identityToAllow")}
            <input value={identityId} onChange={(e) => setIdentityId(e.target.value)} placeholder="00000000-0000-0000-0000-000000000000" required />
          </label>
          <button className="action" type="submit" disabled={!selected}>{t("access.allow")}</button>
        </form>
      )}

      <div className="table-wrap">
        <table>
          <thead>
            <tr><th>{t("access.allowedId")}</th><th>{t("common.since")}</th>{canWrite && <th></th>}</tr>
          </thead>
          <tbody>
            {identities.map((i) => (
              <tr key={i.identityId}>
                <td className="mono">{i.identityId}</td>
                <td>{new Date(i.createdAtUtc).toLocaleDateString("fr-FR")}</td>
                {canWrite && (
                  <td>
                    <button
                      className="ghost"
                      onClick={() => void report(api.unmapIdentity(selected, i.identityId), t("access.removed"))}
                    >
                      {t("common.remove")}
                    </button>
                  </td>
                )}
              </tr>
            ))}
            {identities.length === 0 && (
              <tr><td colSpan={canWrite ? 3 : 2}><p className="empty">{t("access.nobody")}</p></td></tr>
            )}
          </tbody>
        </table>
      </div>
      {feedback && <p className={`feedback ${feedback.ok ? "ok" : "error"}`}>{feedback.text}</p>}
    </section>
  );
}

/** L'URL du connecteur MCP de l'environnement sélectionné, prête à être remise au consultant. */
function Connector(props: { tenant: Tenant | null; mcpBaseUrl: string }) {
  const { tenant, mcpBaseUrl } = props;
  const { t } = useT();
  const [copied, setCopied] = useState(false);

  if (!tenant) return null;

  if (!tenant.connectorPath) {
    return <p className="empty">{t("access.noConnector")}</p>;
  }

  const url = `${mcpBaseUrl}${tenant.connectorPath}`;

  return (
    <div className="inline" style={{ alignItems: "center", marginTop: 6 }}>
      <p className="mono" style={{ fontSize: 13, background: "var(--surface-2)", border: "1px solid var(--line)", borderRadius: 8, padding: "10px 12px", margin: 0, wordBreak: "break-all", flex: 1 }}>
        {url}
      </p>
      <button
        className="action secondary"
        type="button"
        onClick={() => {
          void navigator.clipboard.writeText(url).then(() => {
            setCopied(true);
            setTimeout(() => setCopied(false), 2000);
          });
        }}
      >
        {copied ? t("access.copied") : t("access.copy")}
      </button>
    </div>
  );
}
