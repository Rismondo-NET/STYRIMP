"use client"

import { useSearchParams } from "next/navigation"
import { Button } from "@/components/ui/button"
import { dailyBars, type Amount, type Usage } from "@/lib/azure-costs"
import { date, money, month, percent } from "@/lib/billing"
import { escapeExportCsvCell } from "@/lib/csv-export"
import styles from "./Costs.module.css"

export function AzureTabs({ costs }: { costs: boolean }) {
  const query = new URLSearchParams(useSearchParams().toString())
  query.delete("month")
  query.delete("requestId")
  query.delete("tab")
  const base = query.size ? "?" + query + "&" : "?"
  return <nav className="autopilot-workspace-tabs link-tabs" aria-label="Azure">
    <a href={base + "tab=subscriptions"} aria-current={!costs ? "page" : undefined}>Subscriptions</a>
    <a href={base + "tab=costs"} aria-current={costs ? "page" : undefined}>Costs</a>
  </nav>
}

function download(data: Usage, admin: boolean) {
  const rows = [["Month", "Data through", "State", "Currency", "Group", "Name", "Subscription ID",
    ...(admin ? ["Microsoft cost", "Markup (%)"] : []), "Estimated price before tax"]]
  for (const [group, items] of [["Month", [{ name: data.month!, total: data.total, cost: data.cost }]], ["Day", data.days],
    ["Subscription", data.subscriptions], ["Service", data.services]] as [string, Amount[]][]) {
    for (const item of items) rows.push([data.month!, data.dataThrough, data.billed ? "Billed" : "Open", data.currency,
      group, item.name, item.id ?? "", ...(admin ? [String(item.cost), String(data.markupPercent ?? "")] : []), String(item.total ?? "")])
  }
  const csv = rows.map(row => row.map(escapeExportCsvCell).join(",")).join("\r\n")
  const link = document.createElement("a")
  link.href = URL.createObjectURL(new Blob([csv], { type: "text/csv;charset=utf-8" }))
  link.download = `azure-estimate-${data.month}.csv`
  link.click()
  setTimeout(() => URL.revokeObjectURL(link.href), 1000)
}

function Report({ data, admin }: { data: Usage; admin: boolean }) {
  const price = (value?: number | null) => value == null ? "On request" : money(value, data.currency)
  const useCost = admin && data.total == null
  const previous = useCost ? data.previousCost : data.previousTotal
  const values = data.days.map(item => (useCost ? item.cost : item.total) ?? 0)
  const { zero, bars } = dailyBars(values)
  const width = 100 / bars.length
  function table(title: string, rows: Amount[], daily = false) {
    return <div className="table-wrap autopilot-table-wrap">
      <table className={`ui-table ${styles.amounts}`} aria-label={title}>
        <thead><tr><th>{title}</th>{admin && <th>Microsoft cost</th>}<th>{admin ? "Customer price" : "Price"}</th></tr></thead>
        <tbody>{rows.map(item => <tr key={item.id ?? item.name}>
          <td>{daily ? date(item.name) : item.name}{item.id && item.id !== item.name && <code className="table-secondary-text">{item.id}</code>}</td>
          {admin && <td>{price(item.cost)}</td>}<td>{price(item.total)}</td>
        </tr>)}</tbody>
      </table>
    </div>
  }
  return <>
    <div className={styles.row}>
      <label>Month <select className="ui-input" value={data.month!} onChange={event => {
        const url = new URL(window.location.href)
        url.searchParams.set("month", event.target.value)
        window.location.assign(url)
      }}>{data.months.map(m => <option key={m} value={m}>{month(m)}</option>)}</select></label>
      <span>{data.billed ? "Billed" : "Open"} · Data through {date(data.dataThrough)}</span>
      <Button variant="outline" onClick={() => download(data, admin)}>Download CSV</Button>
    </div>
    <div className={styles.summary}>
      <div><span>{admin ? "Customer price" : "Estimated total"}</span><strong>{price(data.total)}</strong></div>
      {admin && <><div>Microsoft cost<strong>{price(data.cost)}</strong></div><div>Markup<strong>{percent(data.markupPercent ?? null)}</strong></div></>}
      {previous != null && <div>Previous month{!data.billed && " · same days"}{useCost && " · Microsoft cost"}<strong>{price(previous)}</strong></div>}
    </div>
    <p className="table-secondary-text">Estimate before tax, not an invoice. Excludes reservations and savings plans.</p>
    {data.total == null && <p className="notice-banner notice-banner-info">{admin ? "Set a markup to show customer prices." : "Ask your partner for pricing."}</p>}
    {(admin || data.total != null) && <section className={styles.chart}>
      <div className={styles.row}><h2>Daily {useCost ? "Microsoft cost" : "price"}</h2>
        <span className="table-secondary-text">Peak {price(Math.max(...values))}</span></div>
      <svg role="img" aria-label="Daily amounts, with credits below zero. Exact values in the daily table." viewBox="0 0 100 100" preserveAspectRatio="none">
        <line x1="0" x2="100" y1={zero} y2={zero} />
        {bars.map((bar, i) => <rect key={data.days[i].name} x={(i + .1) * width} width={width * .8} {...bar}>
          <title>{`${date(data.days[i].name)} · ${price(values[i])}`}</title>
        </rect>)}
      </svg>
      <div className={styles.axis}>{data.days.map((d, i) => <span key={d.name}>{i % Math.ceil(bars.length / 8) === 0 ? d.name.slice(-2) : ""}</span>)}</div>
      <details><summary>Daily amounts</summary>{table("Date", data.days, true)}</details>
    </section>}
    <section><h2>Subscriptions</h2>{table("Subscription", data.subscriptions)}</section>
    <section><h2>Services</h2>{table("Service", data.services)}</section>
  </>
}

export default function AzureCosts({ data, admin, preview }: { data: Usage | null; admin: boolean; preview?: boolean }) {
  const params = useSearchParams()
  return <div className={`portal-page-stack ${styles.page}`}>
    <h1 className="page-heading">Azure</h1>
    <AzureTabs costs />
    {!data ? <p role="alert">Could not load Azure usage. <a className="summary-link" href={"?" + new URLSearchParams([...params].filter(([key]) => key !== "month"))}>Try the latest month</a></p>
      : !data.month ? <div className="empty-panel">No Azure usage yet. {admin
        ? <a className="summary-link" href={preview ? "/preview/admin-billing?tab=usage" : "/admin/billing?tab=usage"}>Upload a usage file in Billing</a>
        : "Ask your partner to upload the monthly usage file."}</div>
      : <Report data={data} admin={admin} />}
  </div>
}
