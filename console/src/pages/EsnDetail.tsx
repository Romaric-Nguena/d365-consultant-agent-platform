import { useCallback, useEffect, useState } from "react";
import { api, type EsnIdentityRow, type EsnSummary, type Tenant } from "../api";
import { useT } from "../i18n";
import { Icon } from "../Icon";

/**
 * Fiche d'une ESN — le pendant de {@link ClientDetail} un cran au-dessus. Même constat qui l'a
 * motivée : la console savait **créer** une ESN mais plus rien n'était consultable ensuite, donc
 * une faute de frappe au moment de l'onboarding restait gravée et personne ne pouvait vérifier
 * ce qui avait été enregistré.
 *
 * Elle réunit ce qui était éparpillé : ce que l'ESN a déclaré (modifiable), le préfixe d'URL de ses
 * connecteurs, ses clients, et **qui l'administre** — jusqu'ici la seule façon de savoir qui avait
 * accès à un espace était d'interroger l'API à la main.
 */
export function EsnDetail(props: {
  esn: EsnSummary;
  tenants: Tenant[];
  mcpBaseUrl: string;
  onChanged: () => Promise<void>;
}) {
  const { esn, tenants, mcpBaseUrl, onChanged } = props;
  const { t } = useT();
  const [name, setName] = useState(esn.name);
  const [tid, setTid] = useState(esn.entraTenantId ?? "");
  const [conventions, setConventions] = useState(esn.namingConventionsJson ?? "");
  const [identities, setIdentities] = useState<EsnIdentityRow[]>([]);
  const [newIdentity, setNewIdentity] = useState("");
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);
  const [busy, setBusy] = useState(false);

  const loadIdentities = useCallback(() => {
    api.esnIdentities(esn.id).then(setIdentities).catch(() => setIdentities([]));
  }, [esn.id]);

  // Repartir de l'ESN sélectionnée : sans cela, changer de ligne garderait le formulaire précédent.
  useEffect(() => {
    setName(esn.name);
    setTid(esn.entraTenantId ?? "");
    setConventions(esn.namingConventionsJson ?? "");
    setFeedback(null);
    loadIdentities();
  }, [esn, loadIdentities]);

  const report = (promise: Promise<unknown>, okText: string) => {
    setBusy(true);
    setFeedback(null);
    return promise
      .then(async () => { setFeedback({ ok: true, text: okText }); await onChanged(); loadIdentities(); })
      .catch((e: Error) => setFeedback({ ok: false, text: e.message }))
      .finally(() => setBusy(false));
  };

  const environments = tenants.filter((tenant) => tenant.esnShortId === esn.shortId);

  const setSuspended = (suspended: boolean) => {
    // On ne confirme QUE la suspension : c'est elle qui coupe le travail en cours chez le client.
    // Réactiver ne casse rien, donc demander confirmation ne ferait qu'ajouter un clic.
    if (suspended && !window.confirm(t("org.confirmSuspend", { name: esn.name, n: esn.clientCount }))) {
      return;
    }

    void report(
      api.setEsnSuspended(esn.id, suspended),
      suspended ? t("org.suspendedDone") : t("org.resumedDone"),
    );
  };

  return (
    <section className="panel">
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 12, flexWrap: "wrap" }}>
        <h2>
          {esn.name}{" "}
          {esn.isSuspended && <span className="badge suspended">{t("common.suspended")}</span>}
        </h2>
        <div style={{ display: "flex", alignItems: "center", gap: 12 }}>
          <span className="mono">n°{esn.shortId}</span>
          <button
            className={esn.isSuspended ? "action secondary" : "ghost danger"}
            onClick={() => setSuspended(!esn.isSuspended)}
            disabled={busy}
          >
            {esn.isSuspended ? t("org.resume") : t("org.suspend")}
          </button>
        </div>
      </div>

      {/* Le bandeau dit la CONSÉQUENCE, pas seulement l'état : sans lui, un administrateur voyait
          ses environnements refuser toute écriture sans une ligne d'explication à l'écran. */}
      {esn.isSuspended && (
        <p className="feedback error">{t("org.suspendedNotice", { n: esn.clientCount })}</p>
      )}

      <dl className="facts">
        <div>
          <dt>{t("org.connectorPrefix")}</dt>
          {/* Le numéro court est ce qui apparaît réellement dans les URL de ses environnements. */}
          <dd className="mono">{mcpBaseUrl}/mcp/{esn.shortId}/…</dd>
        </div>
        <div><dt>{t("org.subscribedSince")}</dt><dd>{new Date(esn.createdAtUtc).toLocaleDateString("fr-FR")}</dd></div>
        <div>
          <dt>{t("org.column.isolation")}</dt>
          <dd>
            {esn.isolation === "isolated"
              ? <><span className="badge ok">{t("org.isolated")}</span> {t("org.isolatedHint")}</>
              : <><span className="badge neutral">{t("org.shared")}</span> {t("org.sharedHint")}</>}
          </dd>
        </div>
        <div><dt>{t("org.column.environments")}</dt><dd>{esn.clientCount}</dd></div>
      </dl>

      {/* --- Ce que l'organisation a déclaré (modifiable) ---------------------------------- */}
      <section className="form-section">
        <h3><Icon name="organizations" size={16} />{t("org.stored")}</h3>
      <div className="inline">
        <label className="field grow">{t("common.name")}
          <input value={name} onChange={(e) => setName(e.target.value)} />
        </label>
        <label className="field grow">{t("org.entraDirectory")}
          <input value={tid} onChange={(e) => setTid(e.target.value)} placeholder="00000000-0000-0000-0000-000000000000" />
        </label>
      </div>
      <label className="field">{t("org.conventions")}
        <textarea value={conventions} onChange={(e) => setConventions(e.target.value)} spellCheck={false}
          placeholder='{"columnPatterns":{"integer":"^[a-z0-9]*int$"}}' />
      </label>
      <button
        className="action"
        type="button"
        disabled={busy || !name.trim()}
        onClick={() => void report(
          api.updateEsn(esn.id, {
            name: name.trim(),
            entraTenantId: tid.trim() || undefined,
            namingConventionsJson: conventions.trim() || undefined,
          }),
          t("org.saved"),
        )}
      >
        {t("common.save")}
      </button>
      </section>

      {/* --- Ses environnements ------------------------------------------------------------ */}
      <p className="eyebrow" style={{ marginTop: 18 }}>{t("org.environments")}</p>
      <div className="table-wrap">
        <table>
          <thead><tr><th>{t("env.column.name")}</th><th>{t("env.column.connector")}</th><th>{t("common.state")}</th></tr></thead>
          <tbody>
            {environments.map((env) => (
              <tr key={env.schema}>
                <td>{env.displayName}</td>
                <td className="mono">{env.connectorPath ?? "—"}</td>
                <td>{env.isSuspended
                  ? <span className="badge suspended">{t("common.suspended")}</span>
                  : <span className="badge ok">{t("common.active")}</span>}</td>
              </tr>
            ))}
            {environments.length === 0 && (
              <tr><td colSpan={3}><p className="empty">{t("org.noEnvironments")}</p></td></tr>
            )}
          </tbody>
        </table>
      </div>

      {/* --- Qui administre cet espace ------------------------------------------------------ */}
      <p className="eyebrow" style={{ marginTop: 18 }}>{t("org.admins")}</p>
      <div className="table-wrap">
        <table>
          <thead><tr><th>{t("org.person")}</th><th>{t("common.identifier")}</th><th>{t("common.since")}</th><th></th></tr></thead>
          <tbody>
            {identities.map((i) => (
              <tr key={i.identityId}>
                <td>{i.displayName ?? "—"}</td>
                <td className="mono">{i.identityId}</td>
                <td>{new Date(i.createdAtUtc).toLocaleDateString("fr-FR")}</td>
                <td>
                  <button className="ghost" type="button" disabled={busy}
                    onClick={() => void report(
                      api.unmapEsnIdentity(esn.id, i.identityId),
                      t("org.accessRemoved", { name: i.displayName ?? i.identityId }),
                    )}>
                    {t("common.remove")}
                  </button>
                </td>
              </tr>
            ))}
            {identities.length === 0 && (
              <tr><td colSpan={4}><p className="empty">{t("org.noAdmins")}</p></td></tr>
            )}
          </tbody>
        </table>
      </div>
      <form className="inline" onSubmit={(e) => {
        e.preventDefault();
        void report(api.mapEsnIdentity(esn.id, newIdentity.trim(), newIdentity.trim()), t("org.accessGranted"))
          .then(() => setNewIdentity(""));
      }}>
        <label className="field grow">{t("org.attachPerson")}
          <input value={newIdentity} onChange={(e) => setNewIdentity(e.target.value)} placeholder="admin@esn.example" />
        </label>
        <button className="action secondary" type="submit" disabled={busy || !newIdentity.trim()}>{t("common.attach")}</button>
      </form>
      <p className="empty">{t("org.inviteHint")}</p>

      {feedback && <p className={`feedback ${feedback.ok ? "ok" : "error"}`}>{feedback.text}</p>}
    </section>
  );
}
