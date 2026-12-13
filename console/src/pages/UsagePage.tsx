import { useCallback, useEffect, useMemo, useState } from "react";
import { api, type Tenant, type UsageRow } from "../api";
import { useT } from "../i18n";
import { Icon } from "../Icon";
import { BarRows, TrendChart, type Point } from "../Chart";

function currentMonth(): string {
  return new Date().toISOString().slice(0, 7);
}

export function UsagePage(props: { tenants: Tenant[]; selected: string; onSelect: (schema: string) => void }) {
  const { t, lang } = useT();
  const { tenants, selected, onSelect } = props;
  const [month, setMonth] = useState(currentMonth());
  const [rows, setRows] = useState<UsageRow[]>([]);
  const [history, setHistory] = useState<UsageRow[]>([]);
  const [error, setError] = useState("");

  const refresh = useCallback(() => {
    if (!selected || !month) return;
    setError("");
    api.usage(selected, month)
      .then(setRows)
      .catch((e: Error) => setError(e.message));
    // L'historique ne dépend pas du mois choisi : il donne la tendance dans laquelle ce mois se
    // situe. Sans lui, un chiffre isolé ne dit pas s'il est haut ou bas pour ce client.
    api.usageHistory(selected).then(setHistory).catch(() => setHistory([]));
  }, [selected, month]);

  useEffect(refresh, [refresh]);

  const monthLabel = useCallback(
    (m: string) => new Date(`${m}-01T00:00:00Z`).toLocaleDateString(lang === "fr" ? "fr-FR" : "en-GB", { month: "short" }),
    [lang],
  );

  const trend = useMemo<Point[]>(() => {
    const perMonth = new Map<string, number>();
    history.forEach((r) => perMonth.set(r.month, (perMonth.get(r.month) ?? 0) + r.calls));
    return [...perMonth.entries()]
      .sort(([a], [b]) => a.localeCompare(b))
      .slice(-12) // au-delà d'un an, les libellés se chevauchent et la courbe ne se lit plus
      .map(([m, calls]) => ({ label: monthLabel(m), value: calls }));
  }, [history, monthLabel]);

  const breakdown = useMemo<Point[]>(() => {
    const perKind = new Map<string, number>();
    rows.forEach((r) => perKind.set(r.kind, (perKind.get(r.kind) ?? 0) + r.calls));
    return [...perKind.entries()].sort((a, b) => b[1] - a[1]).map(([kind, calls]) => ({ label: kind, value: calls }));
  }, [rows]);

  const monthCalls = breakdown.reduce((sum, p) => sum + p.value, 0);
  const peak = useMemo(() => {
    const perMonth = new Map<string, number>();
    history.forEach((r) => perMonth.set(r.month, (perMonth.get(r.month) ?? 0) + r.calls));
    return [...perMonth.entries()].sort((a, b) => b[1] - a[1])[0] ?? null;
  }, [history]);

  return (
    <>
      <section className="panel">
        <h2>{t("usage.title")}</h2>
        <form className="inline" onSubmit={(e) => e.preventDefault()}>
          <label className="field">
            {t("nav.environments")}
            <select value={selected} onChange={(e) => onSelect(e.target.value)}>
              {tenants.map((tenant) => <option key={tenant.schema} value={tenant.schema}>{tenant.displayName}</option>)}
            </select>
          </label>
          <label className="field">
            {t("common.month")}
            <input type="month" value={month} onChange={(e) => setMonth(e.target.value)} />
          </label>
          <button className="ghost" type="button" onClick={refresh}><Icon name="refresh" size={15} />{t("common.refresh")}</button>
          <a href={selected && month ? api.usageExportUrl(selected, month) : "#"} download>
            <button className="action" type="button" disabled={!selected || !month}>
              <Icon name="download" size={15} />{t("usage.export")}
            </button>
          </a>
          <a href={selected && month ? api.usageReportUrl(selected, month) : "#"} download>
            <button className="ghost" type="button" disabled={!selected || !month}>
              <Icon name="report" size={15} />{t("usage.report")}
            </button>
          </a>
        </form>
        {error && <p className="feedback error">{error}</p>}

        <div className="kpis" style={{ marginTop: 12 }}>
          <div className="kpi">
            <span className="k-icon"><Icon name="usage" size={19} /></span>
            <div className="k-label">{t("usage.monthTotal")}</div>
            <div className="k-value">{monthCalls.toLocaleString()}</div>
          </div>
          <div className="kpi">
            <span className="k-icon"><Icon name="activity" size={19} /></span>
            <div className="k-label">{t("usage.kindCount")}</div>
            <div className="k-value">{breakdown.length}</div>
          </div>
          <div className="kpi">
            <span className="k-icon"><Icon name="clock" size={19} /></span>
            <div className="k-label">{t("usage.peakMonth")}</div>
            <div className="k-value" style={{ fontSize: 19 }}>{peak ? `${peak[0]} · ${peak[1].toLocaleString()}` : "—"}</div>
          </div>
        </div>
      </section>

      {trend.length > 0 && (
        <section className="panel">
          <TrendChart points={trend} ariaLabel={t("usage.trend")} unit={t("common.calls").toLowerCase()} />
        </section>
      )}

      {breakdown.length > 0 && (
        <section className="panel">
          <h2>{t("usage.breakdown")}</h2>
          <BarRows points={breakdown} total={monthCalls} />
        </section>
      )}

      <section className="panel">
        <h2>{t("usage.detail")}</h2>
        <p className="empty">{t("usage.basis")}</p>
        <div className="table-wrap">
          <table>
            <thead>
              <tr><th>{t("common.month")}</th><th>{t("usage.kind")}</th><th>{t("usage.unit")}</th><th>{t("common.calls")}</th><th>{t("common.quantity")}</th></tr>
            </thead>
            <tbody>
              {rows.map((row) => (
                <tr key={`${row.month}-${row.kind}-${row.unit}`}>
                  <td>{row.month}</td>
                  <td>{row.kind}</td>
                  <td>{row.unit}</td>
                  <td className="num">{row.calls}</td>
                  <td className="num">{row.quantity}</td>
                </tr>
              ))}
              {rows.length === 0 && <tr><td colSpan={5}><p className="empty">{t("usage.empty")}</p></td></tr>}
            </tbody>
          </table>
        </div>
      </section>
    </>
  );
}
