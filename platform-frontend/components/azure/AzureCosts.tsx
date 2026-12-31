"use client"

import { useEffect } from "react"
import { reportWatch } from "@/lib/azure-sync"
import { useRouter, useSearchParams } from "next/navigation"
import { TableWrap } from "@/components/ui/table"
import { Button } from "@/components/ui/button"
import { dailyBars, forecastCoverage, forecastMethod, forecastReason, reportSubscriptions, usageCsv, type Amount, type Usage } from "@/lib/azure-costs"
import { billing, date, money, month, percent } from "@/lib/billing"
import { BillingTabs, type PortalBilling } from "@/components/billing/AzureUsage"
import styles from "./Costs.module.css"
import { ADMIN_PREFIX } from "@/lib/navigation"

function download(data: Usage, admin: boolean) {
  const link = document.createElement("a")
  link.href = URL.createObjectURL(new Blob([usageCsv(data, admin)], { type: "text/csv;charset=utf-8" }))
  link.download = `azure-estimate-${data.month}.csv`
  link.click()
  setTimeout(() => URL.revokeObjectURL(link.href), 1000)
}

function Report({ data, admin }: { data: Usage; admin: boolean }) {
  const price = (value?: number | null) => value == null ? "On request" : money(value, data.currency)
  const forecast = data.forecast
  const reason = forecast && forecastReason(forecast.reason, data.month!)
  const subscriptions = reportSubscriptions(data)
  const coverage = forecast && forecastCoverage(forecast, subscriptions.length === 1)
  // Without any projection the forecast only repeats the amount so far.
  const projection = forecast && forecast.withoutProjection !== subscriptions.length ? forecast : null
  const method = projection && forecastMethod(projection)
  const useCost = admin && data.total == null
  const previous = useCost ? data.previousCost : data.previousTotal
  const values = data.days.map(item => (useCost ? item.cost : item.total) ?? 0)
  const { zero, bars } = dailyBars(values)
  const width = 100 / bars.length
  function amount(label: string, value?: number | null, projected?: number | null) {
    return <td data-label={label}><span>{price(value)}</span>
      {projected != null && <span className={styles.projected}>Month-end {price(projected)}</span>}
    </td>
  }
  const projected = (item: Amount) => item.forecast?.withoutProjection ? undefined : item.forecast
  function table(title: string, rows: Amount[], daily = false) {
    return <TableWrap className="autopilot-table-wrap">
      <table className={`ui-table ${styles.amounts}`} aria-label={`Amounts by ${title.toLowerCase()}`}>
        <thead><tr><th>{title}</th>{admin && <th>Microsoft cost</th>}<th>{admin ? "Customer price" : "Price"}</th></tr></thead>
        <tbody>{rows.map(item => <tr key={item.id ?? item.name}>
          <td>{daily ? date(item.name) : item.name}{item.id && item.id !== item.name && <code className="table-secondary-text">{item.id}</code>}
            {item.forecast && subscriptions.length > 1 && <span className="table-secondary-text">{forecastCoverage(item.forecast, true)}</span>}
          </td>
          {admin && amount("Microsoft cost", item.cost, projected(item)?.cost)}
          {amount(admin ? "Customer price" : "Price", item.total, projected(item)?.total)}
        </tr>)}</tbody>
      </table>
    </TableWrap>
  }
  return <>
    <div className={styles.row}>
      <label>Month <select className="ui-input" value={data.month!} onChange={event => {
        const url = new URL(window.location.href)
        url.searchParams.set("month", event.target.value)
        window.location.assign(url)
      }}>{data.months.map(m => <option key={m} value={m}>{month(m)}</option>)}</select></label>
      <label>Subscription <select className="ui-input" value={data.subscriptionId ?? ""} onChange={event => {
        const url = new URL(window.location.href)
        url.searchParams.set("month", data.month!)
        if (event.target.value) url.searchParams.set("subscriptionId", event.target.value)
        else url.searchParams.delete("subscriptionId")
        window.location.assign(url)
      }}>
        <option value="">All subscriptions</option>
        {data.subscriptions.map(item => <option key={item.id} value={item.id!}>{item.name}</option>)}
      </select></label>
      <span>Provisional · Data through {date(data.dataThrough)} · Updated {date(data.lastSyncedAt, true)} (Vienna)</span>
      <Button variant="outline" onClick={() => download(data, admin)}>Download CSV</Button>
    </div>
    {data.stale && <p className="notice-banner notice-banner-warning" role="status">These estimates may be out of date. The last successful snapshot is shown.</p>}
    <div className={styles.summary}>
      <div>{admin ? "Customer price" : "Estimated total"}{forecast && " so far"}<strong>{price(data.total)}</strong></div>
      {projection?.total != null && <div>{admin ? "Forecast customer price" : "Month-end forecast"}<strong>{price(projection.total)}</strong></div>}
      {admin && <>
        <div>Microsoft cost{forecast && " so far"}<strong>{price(data.cost)}</strong></div>
        {projection?.cost != null && <div>Forecast Microsoft cost<strong>{price(projection.cost)}</strong></div>}
        <div>Azure markup<strong>{percent(data.markupPercent ?? null)}</strong></div>
      </>}
      {previous != null && <div>Previous month · same days{useCost && " · Microsoft cost"}<strong>{price(previous)}</strong></div>}
      {reason && <div className={styles.forecastNote}>{reason}</div>}
      {coverage && <div className={styles.forecastNote}>{coverage}</div>}
      {method && <div className={styles.forecastNote}>{method}</div>}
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
    <section><h2>Subscriptions</h2>{table("Subscription", subscriptions)}</section>
    <section><h2>Services</h2>{table("Service", data.services)}</section>
  </>
}

export default function AzureCosts({ data, error, admin, preview, access, customerId, watch }: {
  data: Usage | null; error?: string | null; admin: boolean; preview?: boolean; access?: PortalBilling; customerId?: string; watch?: string | null
}) {
  const params = useSearchParams()
  const router = useRouter()
  useEffect(() => {
    if (!admin || preview || !watch) return
    const controller = new AbortController()
    let reading = false
    const timer = setInterval(async () => {
      if (document.hidden || reading) return
      reading = true
      try {
        const response = await fetch(billing + "/azure-costs/sync", { cache: "no-store", signal: controller.signal })
        if (!response.ok) return
        const next = reportWatch(await response.json())
        if (!controller.signal.aborted && next !== watch) router.refresh()
      } catch {
        // Keep the readable snapshot and retry on the next check.
      } finally { reading = false }
    }, 15000)
    return () => { clearInterval(timer); controller.abort() }
  }, [admin, preview, router, watch])
  const without = (...keys: string[]) => "?" + new URLSearchParams([...params].filter(([key]) => !keys.includes(key)))
  return <div className={`portal-page-stack ${styles.page}`}>
    <h1 className="page-heading">Billing</h1>
    {(admin || access?.licenseBilling || access?.invoices) && <BillingTabs admin={admin} access={access} tab="azure" />}
    {admin && customerId && <p className="autopilot-stats">
      <span>{data?.portalVisible == null ? "Portal access unavailable" : data.portalVisible
        ? "Azure billing is visible to this customer." : "Azure billing is hidden from this customer."}</span>
      <a className="summary-link" href={`${preview ? "/preview" : ADMIN_PREFIX}/customer?customerId=${encodeURIComponent(customerId)}#portal-access`}>Manage portal access</a>
    </p>}
    {admin && watch && <p role="status">Azure usage is updating. This report refreshes when new estimates are available.</p>}
    {!data ? <div className="empty-panel" role="alert"><p>{error ?? "Could not load Azure usage. Reload the page to try again."}</p>
        {params.has("subscriptionId") && <p><a className="summary-link" href={without("subscriptionId")}>Show all subscriptions{params.get("month") ? " for this month" : ""}</a></p>}
        {params.has("month") && <p><a className="summary-link" href={without("month", "subscriptionId")}>Show the latest month</a></p>}
      </div>
      : !data.month ? <div className="empty-panel">No Azure usage yet. {admin
        ? <a className="summary-link" href={"?tab=usage" + (customerId ? "&customerId=" + encodeURIComponent(customerId) : "")}>Check Azure sync</a>
        : "Costs will appear after the next update."}</div>
      : <Report data={data} admin={admin} />}
  </div>
}
