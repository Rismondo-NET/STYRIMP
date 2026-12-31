"use client"

import { useEffect, useState } from "react"
import { useSearchParams } from "next/navigation"
import { Button } from "@/components/ui/button"
import { billing, count, date, month } from "@/lib/billing"
import { useServerNow } from "@/lib/server-clock"
import { buildLinks } from "@/lib/navigation"
import { sourceLink } from "@/lib/source"
import { emptyResult, failedLines, groupFailures, kinds, nextCheck, noUsageHeading, periodName, periodStatus, progress, syncSummary, retryLines, storedFigures, type FailedPeriod, type SyncStatus } from "@/lib/azure-sync"
import styles from "../azure/Costs.module.css"

const path = billing + "/azure-costs/sync"
const guide = sourceLink(process.env.STYRIMP_VERSION || "").replace("/tree/", "/blob/") + "/docs/AZURE-COSTS.md"
const labels = { off: "Off", never: "Waiting for first sync", waiting: "Queued", running: "Syncing", ok: "Up to date", failed: "Sync failed" }
const stages: Record<string, string> = {
  signin: "Sign-in", connection: "Connection", request: "Request to Microsoft", operation: "Preparation at Microsoft", manifest: "File list",
  download: "Download", file: "File check", rows: "Usage lines", storing: "Saving", unknown: "Check",
}
export type { SyncStatus }

function SupportLine({ line, period }: { line: string; period?: string }) {
  const [copied, setCopied] = useState("")
  async function copy() {
    try { await navigator.clipboard.writeText(line); setCopied("Copied.") } catch { setCopied("Select the line and copy it manually.") }
  }
  return <div className={styles.support}>
    <span className={styles.line}>Support line{period && ` · ${period}`}<code>{line}</code></span>
    <Button variant="outline" onClick={() => void copy()}>Copy line</Button>
    <span role="status">{copied}</span>
  </div>
}

function Failure({ group, backgroundJobs, preview, now }: { group: FailedPeriod[]; now: number; backgroundJobs?: boolean; preview?: boolean }) {
  const item = group[0]
  const links = buildLinks({ variant: "admin", roles: [], preview })
  const targets: Record<string, [string, string]> = {
    "permission-guide": [guide + "#entra-administrator", "Open the permission steps"],
    "failure-guide": [guide + "#when-a-sync-fails", "Open the troubleshooting steps"],
    "app-registrations": [links.clientSecrets, "Open App registrations"],
    "region-settings": [links.region, "Open Region settings"],
  }
  const target = item.link ? targets[item.link] : undefined
  return <li>
    <strong>{group.length > 1 ? "Both billing periods" : periodName(item.period)} · {stages[item.stage] ?? stages.unknown}</strong>
    <span>{item.category ? kinds[item.category] + ". " : ""}{item.message}</span>
    {item.nextStep && (item.needsAction || backgroundJobs !== false) && <span><b>{item.needsAction ? "What to do:" : "Nothing to do now:"}</b> {item.nextStep} {target && <a className="summary-link" href={target[0]}
      {...(target[0].startsWith("http") ? { target: "_blank", rel: "noreferrer" } : {})}>{target[1]}</a>}</span>}
    {failedLines(group, value => date(value, true)).map(line => <span key={line}>{line}</span>)}
    {retryLines(group, value => date(value, "seconds"), backgroundJobs, now).map(line => <span key={line}>{line}</span>)}
    {group.map(p => p.diagnostic && <SupportLine key={p.period} period={group.length > 1 ? periodName(p.period) : undefined} line={p.diagnostic} />)}
  </li>
}

export type PortalBilling = { licenseBilling: boolean; azureBilling: boolean; invoices: boolean }

export function BillingTabs({ tab = "licenses", admin = true, access }: {
  tab?: "licenses" | "recurring-sales" | "quotations" | "azure" | "usage" | "invoices" | "customer-invoices"; admin?: boolean; access?: PortalBilling
}) {
  const params = useSearchParams()
  const kept = new URLSearchParams([...params].filter(([key]) => ["customerId", "month", "subscriptionId"].includes(key))).toString()
  const base = kept ? `?${kept}&` : "?"
  return <nav className="autopilot-workspace-tabs link-tabs" aria-label="Billing">
    {(admin || access?.licenseBilling) && <a href={base + "tab=licenses"} aria-current={tab === "licenses" ? "page" : undefined}>Licenses</a>}
    {admin && <a href={base + "tab=recurring-sales"} aria-current={tab === "recurring-sales" ? "page" : undefined}>Recurring sales</a>}
    {admin && <a href={base + "tab=quotations"} aria-current={tab === "quotations" ? "page" : undefined}>Quotations</a>}
    {(admin || access?.azureBilling) && <a href={base + "tab=azure"} aria-current={tab === "azure" ? "page" : undefined}>Azure</a>}
    {(admin || access?.invoices) && <a href={base + "tab=customer-invoices"} aria-current={tab === "customer-invoices" ? "page" : undefined}>{admin ? "Customer invoices" : "Invoices"}</a>}
    {admin && <a href={base + "tab=usage"} aria-current={tab === "usage" ? "page" : undefined}>Azure sync</a>}
    {admin && <a href={base + "tab=invoices"} aria-current={tab === "invoices" ? "page" : undefined}>Microsoft invoices</a>}
  </nav>
}

export default function AzureUsage({ initial, preview }: { initial: SyncStatus | null; preview?: boolean }) {
  const params = useSearchParams()
  const [status, setStatus] = useState(initial)
  const now = useServerNow(status?.readAt, [status?.earliestCheckAt, status?.nextAttemptAt,
    ...status?.failedPeriods?.map(item => item.nextAttemptAt) ?? []].map(at => Date.parse(at ?? "")))
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  useEffect(() => {
    if (preview || busy || !status?.enabled) return
    const controller = new AbortController()
    const timer = setInterval(async () => {
      if (document.hidden) return
      try {
        const response = await fetch(path, { cache: "no-store", signal: controller.signal })
        if (!response.ok) throw new Error()
        setStatus(await response.json())
        setError("")
      } catch {
        if (!controller.signal.aborted) setError("Could not refresh the sync status. Reload the page.")
      }
    }, 15000)
    return () => { clearInterval(timer); controller.abort() }
  }, [busy, preview, status?.enabled])

  async function change(run: boolean) {
    if (!status || busy) return
    setBusy(true)
    setError("")
    try {
      if (preview) {
        setStatus({ ...status, enabled: run || !status.enabled, state: run || !status.enabled ? "waiting" : "off",
          periods: status.periods?.map(item => ({ ...item, state: "waiting", startedAt: null })), waitingForInvoices: false, earliestCheckAt: null,
          message: null, problem: null, nextAttemptAt: null })
        return
      }
      const response = await fetch(path + (run ? "/run" : ""), run ? { method: "POST" } : {
        method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ enabled: !status.enabled }),
      })
      if (!response.ok) setError((await response.json()).message || "Could not change the sync. Try again.")
      const updated = await fetch(path, { cache: "no-store" })
      if (!updated.ok) throw new Error()
      setStatus(await updated.json())
    } catch { setError("Could not confirm the change. Reload the page before trying again.") }
    finally { setBusy(false) }
  }
  const current = status && progress(status)
  const summary = status && syncSummary(status)
  const report = new URLSearchParams({ tab: "azure" })
  const customer = params.get("customerId")
  if (customer) report.set("customerId", customer)
  const latest = status?.months.reduce<string | null>((at, item) =>
    !at || Date.parse(item.syncedAt) > Date.parse(at) ? item.syncedAt : at, null)
  const ready = status?.periods?.find(item => item.state === "available")
  if (ready) report.set("month", ready.month)
  return <section className={`portal-page-stack ${styles.page}`}>
    <h1 className="page-heading">Billing</h1>
    <BillingTabs tab="usage" />
    {!status ? <p role="alert">Sync status is unavailable. Reload the page to try again.</p> : <>
      <div className={styles.row}>
        <label><input className="customers-switch" type="checkbox" role="switch" checked={status.enabled}
          onChange={() => void change(false)} disabled={busy} />Sync Azure costs daily</label>
        <Button onClick={() => void change(true)} disabled={busy || !status.enabled || status.backgroundJobs === false || ["running", "waiting"].includes(status.state)}>Sync now</Button>
      </div>
      {error && <p role="alert" className="notice-banner notice-banner-error">{error}</p>}
      <div className={styles.summary} role="status">
        <div>Status<strong>{status.stale && status.state === "ok" ? "Out of date" : labels[status.state]}</strong></div>
        {status.lastSuccessAt || !latest ? <div>Last successful sync (Vienna time)<strong>{status.lastSuccessAt ? date(status.lastSuccessAt, true) : "No complete sync yet"}</strong></div>
          : <div>Latest snapshot (Vienna time)<strong>{date(latest, true)}</strong></div>}
        <div>Earliest next check<strong>{nextCheck(status, now, value => date(value, "seconds"))}</strong></div>
      </div>
      {status.enabled && Boolean(status.periods?.length) && <section aria-label="Billing period progress" aria-live="polite">
        {summary && <p className={styles.progress}>{summary} {ready && <a className="summary-link" href={"?" + report}>Open Azure report</a>}</p>}
        <dl className={styles.periods}>
          {status.periods?.map(item => <div key={item.period}>
            <dt>{item.period === "current" ? "Current month" : "Previous month"} · {month(item.month)}</dt>
            <dd>{periodStatus(item, value => date(value, true))}
              {item.hasSnapshot && (item.state === "waiting" || item.state === "preparing") && " Earlier estimates are available."}</dd>
          </div>)}
        </dl>
      </section>}
      {status.enabled && Boolean(status.message || status.failedPeriods?.length) && <div role={current ? undefined : "alert"} className={`notice-banner ${current ? "notice-banner-info" : "notice-banner-warning"} ${styles.failed}`}>{status.failedPeriods?.length ? <>
        {current ?? "Azure usage could not be updated."} Stored estimates are unchanged for the affected period.
        <ul className={styles.failures}>{groupFailures(status.failedPeriods).map(group => <Failure key={group[0].period} group={group} now={now} backgroundJobs={status.backgroundJobs} preview={preview} />)}</ul></> : <>{current} {status.message}</>}</div>}
      {(!status.enabled || status.problem === "permission") && <div>
        <h2>Microsoft Graph access</h2>
        <p>In Entra, check the Microsoft Graph application permission <strong>PartnerBilling.Read.All</strong> on STYRIMP - Partner Center. Microsoft invoice import uses the same grant, which allows billing reads for the entire partner account. If missing, ask a Privileged Role Administrator or Global Administrator to review the request. Grant admin consent applies the whole list and removes unlisted tenant-wide grants. If a required grant cannot be listed, use Microsoft Graph to grant only the billing permission.</p>
        <p>Only direct bill partners and indirect providers with usage billing in the Microsoft public cloud can use this sync.</p>
      </div>}
      {status.enabled && status.backgroundJobs === false && !status.failedPeriods?.length && <p className="notice-banner notice-banner-warning">Background jobs are off, so Azure costs are not updated. Turn them on in Settings &gt; General.</p>}
      {!status.enabled && <p>Sync is off. Existing estimates stay available.</p>}
      <section><h2>Monthly snapshots</h2>
        {status.months.length > 0 && status.problem && status.enabled && <p className="notice-banner notice-banner-info">
          {storedFigures}</p>}
        {!status.months.length ? <div className="empty-panel" role="status">{emptyResult(status) === "reported-none" ? <>
          <strong>{noUsageHeading(status.lastSuccessAt!, value => date(value, true))}</strong>
          <p>This does not show that there is none. STYRIMP cannot tell from an empty answer whether there was no usage or Microsoft returned nothing for another reason. It draws no conclusion about permissions from it. {status.enabled && status.backgroundJobs !== false ? "See the earliest next check above." : ""}</p></> :
          current ? "No estimates are available yet. This page updates automatically." : "No usage yet. No sync has succeeded, so there are no estimates to show."}</div> :
          <div className="table-wrap"><table className={`ui-table ${styles.history}`} aria-label="Monthly snapshots">
            <thead><tr><th>Month</th><th>Data through</th><th>Updated (Vienna time)</th><th>Lines</th><th>Unknown customers</th></tr></thead>
            <tbody>{status.months.map(m => <tr key={m.month}>
              <td>{month(m.month)}<small>Provisional</small>{m.keptEarlierData && <small>Kept earlier data</small>}</td>
              <td data-label="Data through">{date(m.dataThrough)}</td>
              <td data-label="Updated (Vienna time)">{date(m.syncedAt, true)}</td>
              <td data-label="Lines">{count(m.lineCount)}</td>
              <td data-label="Unknown customers">{count(m.unmatchedCustomers)}</td>
            </tr>)}</tbody>
          </table></div>}
      </section>
    </>}
  </section>
}
