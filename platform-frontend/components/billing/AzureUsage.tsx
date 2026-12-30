"use client"

import { useEffect, useState } from "react"
import { useSearchParams } from "next/navigation"
import { Button } from "@/components/ui/button"
import { billing, count, date, month } from "@/lib/billing"
import styles from "../azure/Costs.module.css"

const path = billing + "/azure-costs/sync"
const labels = { off: "Off", never: "Waiting for first sync", waiting: "Queued", running: "Syncing", ok: "Up to date", failed: "Sync failed" }
const stages: Record<string, string> = {
  signin: "Sign-in", connection: "Connection", request: "Request to Microsoft", operation: "Preparation at Microsoft", manifest: "File list",
  download: "Download", file: "File check", rows: "Usage lines", storing: "Saving", unknown: "Check",
}
export type SyncStatus = {
  enabled: boolean; state: keyof typeof labels; stale: boolean; problem: string | null; message: string | null
  lastAttemptAt: string | null; lastSuccessAt: string | null; nextAttemptAt: string | null
  /** Absent in answers of an older API. */
  failedPeriods?: { period: "current" | "last"; problem: string; stage: string; reason: string | null; message: string; nextAttemptAt: string | null }[]
  months: { month: string; syncedAt: string; dataThrough: string; lineCount: number; unmatchedCustomers: number; keptEarlierData: boolean }[]
}

export function BillingTabs({ tab = "licenses", admin = true }: { tab?: "licenses" | "azure" | "usage" | "invoices"; admin?: boolean }) {
  const params = useSearchParams()
  const kept = new URLSearchParams([...params].filter(([key]) => ["customerId", "month", "subscriptionId"].includes(key))).toString()
  const base = kept ? `?${kept}&` : "?"
  return <nav className="autopilot-workspace-tabs link-tabs" aria-label="Billing">
    <a href={base + "tab=licenses"} aria-current={tab === "licenses" ? "page" : undefined}>Licenses</a>
    <a href={base + "tab=azure"} aria-current={tab === "azure" ? "page" : undefined}>Azure</a>
    {admin && <a href={base + "tab=usage"} aria-current={tab === "usage" ? "page" : undefined}>Azure sync</a>}
    {admin && <a href={base + "tab=invoices"} aria-current={tab === "invoices" ? "page" : undefined}>Microsoft invoices</a>}
  </nav>
}

export default function AzureUsage({ initial, preview }: { initial: SyncStatus | null; preview?: boolean }) {
  const [status, setStatus] = useState(initial)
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
        setStatus({ ...status, enabled: run || !status.enabled, state: run ? "running" : status.enabled ? "off" : "waiting",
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
  return <section className={`portal-page-stack ${styles.page}`}>
    <h1 className="page-heading">Billing</h1>
    <BillingTabs tab="usage" />
    {!status ? <p role="alert">Sync status is unavailable. Reload the page to try again.</p> : <>
      <div className={styles.row}>
        <label><input className="customers-switch" type="checkbox" role="switch" checked={status.enabled}
          onChange={() => void change(false)} disabled={busy} />Sync Azure costs daily</label>
        <Button onClick={() => void change(true)} disabled={busy || !status.enabled || ["running", "waiting"].includes(status.state)}>Sync now</Button>
      </div>
      {error && <p role="alert" className="notice-banner notice-banner-error">{error}</p>}
      <div className={styles.summary} role="status">
        <div>Status<strong>{status.stale && status.state === "ok" ? "Out of date" : labels[status.state]}</strong></div>
        <div>Last successful sync (Vienna time)<strong>{status.lastSuccessAt ? date(status.lastSuccessAt, true) : "Never"}</strong></div>
        <div>Next attempt<strong>{status.nextAttemptAt ? date(status.nextAttemptAt, true) : "Not scheduled"}</strong></div>
      </div>
      {status.enabled && status.message && <div role="alert" className="notice-banner notice-banner-warning">{status.failedPeriods?.length ? <>
        Azure usage could not be updated. Stored estimates are unchanged for the affected period.
        <ul className={styles.failures}>{status.failedPeriods.map(p => <li key={p.period}>
          <strong>{p.period === "last" ? "Previous billing period" : "Current billing period"} · {stages[p.stage] ?? stages.unknown}</strong>
          {p.message}{p.nextAttemptAt && ` Next attempt ${date(p.nextAttemptAt, true)}.`}
        </li>)}</ul></> : status.message}</div>}
      {(!status.enabled || status.problem === "permission") && <div>
        <h2>Microsoft Graph access</h2>
        <p>In Microsoft Entra, open the Partner Center integration app under App registrations. Under API permissions, add the Microsoft Graph application permission <strong>PartnerBilling.Read.All</strong>. A tenant administrator must grant admin consent. This allows billing reads for the entire partner account.</p>
        <p>Only direct bill partners and indirect providers with usage billing in the Microsoft public cloud can use this sync.</p>
      </div>}
      {!status.enabled && <p>Sync is off. Existing estimates stay available.</p>}
      <section><h2>Monthly snapshots</h2>
        {!status.months.length ? <div className="empty-panel">No usage yet. Estimates appear after a successful sync with usage.</div> :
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
