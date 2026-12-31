"use client"

import { useEffect, useId, useRef, useState } from "react"
import { useRouter } from "next/navigation"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import Modal from "@/components/ui/modal"
import { useServerNow } from "@/lib/server-clock"
import { useBusy } from "@/lib/busy"
import { date } from "@/lib/billing"
import { exactSigned, importRequest, invoiceHref, invoices, syncLabel, unverified, type InvoiceSync } from "@/lib/partner-invoices"
import { sourceLink } from "@/lib/source"
import costs from "../azure/Costs.module.css"
import styles from "./PartnerInvoices.module.css"

const guide = sourceLink(process.env.STYRIMP_VERSION || "").replace("/tree/", "/blob/") + "/docs/PARTNER-INVOICES.md"
const sync = invoices + "/sync"

async function reply(response: Response, fallback: string) {
  if (response.ok) return ""
  return (await response.json().catch(() => null))?.message || fallback
}

/** The setup of the import, laid out like the Azure cost sync. */
export default function PartnerInvoiceSetup({ initial, preview, hasInvoices, kept }: { initial: InvoiceSync | null; preview?: boolean; hasInvoices: boolean; kept: string }) {
  const router = useRouter()
  const [status, setStatus] = useState(initial)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [notice, setNotice] = useState("")
  const [importing, setImporting] = useState(false)
  useBusy(busy)
  const lastSuccess = useRef(initial?.lastSuccessAt)
  const lastMismatches = useRef(JSON.stringify(initial?.mismatches ?? []))
  // The wait for Microsoft ends by itself, so the page has to notice the time passing.
  const now = useServerNow(undefined, [Date.parse(status?.pollAt ?? ""), Date.parse(status?.nextAttemptAt ?? "")])
  const field = useId()

  useEffect(() => {
    if (preview || busy || importing || !status?.enabled) return
    const controller = new AbortController()
    const timer = setInterval(async () => {
      if (document.hidden) return
      try {
        const response = await fetch(sync, { cache: "no-store", signal: controller.signal })
        if (!response.ok) throw new Error()
        const next: InvoiceSync = await response.json()
        setStatus(next)
        setError("")
        // New invoices arrived while the page was open. One that is not verified does not move the last success.
        const mismatches = JSON.stringify(next.mismatches ?? [])
        if (next.lastSuccessAt !== lastSuccess.current || mismatches !== lastMismatches.current) {
          lastSuccess.current = next.lastSuccessAt
          lastMismatches.current = mismatches
          router.refresh()
        }
      } catch {
        if (!controller.signal.aborted) setError("Could not refresh the import status. Reload the page.")
      }
    }, 15000)
    return () => { clearInterval(timer); controller.abort() }
  }, [busy, importing, preview, router, status?.enabled])

  async function send(request: () => Promise<Response>, success: string, fallback: string) {
    if (!status || busy) return false
    setBusy(true)
    setError("")
    setNotice("")
    try {
      const failure = preview ? "" : await reply(await request(), fallback)
      if (failure) setError(failure)
      else setNotice(success)
      if (!preview) {
        // The revision changes with every change. Read it again, also after a refusal.
        const updated = await fetch(sync, { cache: "no-store" })
        if (!updated.ok) throw new Error()
        setStatus(await updated.json())
        router.refresh()
      }
      return !failure
    } catch {
      setError("Could not confirm the change. Reload the page before trying again.")
      return false
    } finally { setBusy(false) }
  }

  function toggle() {
    if (!status) return
    const enabled = !status.enabled
    void send(() => fetch(sync, { method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ revision: status.revision, enabled }) }),
      enabled ? "Import is on. STYRIMP checks for due work every minute." : "Import is off. Invoices already imported stay available.",
      "Could not change the import. Try again.")
    if (preview) setStatus({ ...status, enabled, state: enabled ? "never" : "off", message: null, problem: null, nextAttemptAt: null })
  }

  function check() {
    if (!status) return
    void send(() => fetch(sync + "/run", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ revision: status.revision }) }),
      "The check is queued. STYRIMP checks for due work every minute.", "Could not start the check. Try again.")
    if (preview) setStatus({ ...status, state: "waiting" })
  }

  const working = !status || busy || ["running", "waiting"].includes(status.state)
  const waitingUntil = status?.pollAt && Date.parse(status.pollAt) > now ? status.pollAt : null
  const earliest = waitingUntil && (!status?.nextAttemptAt || Date.parse(waitingUntil) > Date.parse(status.nextAttemptAt))
    ? waitingUntil : status?.nextAttemptAt
  const permission = !status?.enabled || status.problem === "permission" || status.problem === "signin"
  if (!status) return <p role="alert">The import status is unavailable. Reload the page to try again.</p>
  const mismatches = status.mismatches ?? []
  return <section className={styles.setup} aria-label="Import setup">
    <div className={costs.row}>
      <label><input className="customers-switch" type="checkbox" role="switch" checked={status.enabled}
        onChange={toggle} disabled={busy} />Import Microsoft invoices daily</label>
      <div className={styles.actions}>
        <Button variant="outline" onClick={() => setImporting(true)} disabled={!status.enabled || working || Boolean(waitingUntil)}>Import one invoice</Button>
        <Button onClick={check} disabled={!status.enabled || working || Boolean(waitingUntil)}>Check now</Button>
      </div>
    </div>
    {error && <p role="alert" className="notice-banner notice-banner-error">{error}</p>}
    {notice && !error && <p role="status" className="notice-banner notice-banner-success">{notice}</p>}
    <div className={costs.summary} role="status">
      <div>Status<strong>{syncLabel(status)}</strong></div>
      <div>Last successful import (Vienna time)<strong>{status.lastSuccessAt ? date(status.lastSuccessAt, true) : "Never"}</strong></div>
      <div>Earliest next check<strong>{!status.enabled ? "Not scheduled"
        : earliest && Date.parse(earliest) > now ? date(earliest, "seconds") : "Due now"}</strong></div>
    </div>
    {status.invoiceNumber && status.enabled && <p className="billing-note">Invoice {status.invoiceNumber} is being imported.</p>}
    {waitingUntil && status.enabled && <p className="billing-note">Microsoft asked STYRIMP to wait until {date(waitingUntil, "seconds")}. Check now is available after that.</p>}
    {status.enabled && status.message && <div role="alert" className="notice-banner notice-banner-warning">
      <div className={styles.failure}>
        <p>{status.message} {status.nextStep}</p>
        {status.diagnostic && <SupportLine key={status.diagnostic} line={status.diagnostic} />}
      </div>
    </div>}
    {mismatches.length > 0 && <div role="status" className="notice-banner notice-banner-info">
      <div className={styles.failure}>
        {mismatches.slice(0, 3).map(item => <p key={item.invoiceNumber}>
          <a className="summary-link" href={invoiceHref(item.invoiceNumber, "lines", {}, kept)}>Invoice {item.invoiceNumber}</a>: {unverified.toLowerCase()}, difference {exactSigned(item.difference, item.currency)}.</p>)}
        {mismatches.length > 3 && <p>{mismatches.length - 3} more in the list below are not verified either.</p>}
        <p>Compare {mismatches.length === 1 ? "it" : "them"} with Partner Center. {status.enabled
          ? "STYRIMP checks again automatically." : "Turn on the import so STYRIMP can check again."}</p>
      </div>
    </div>}
    {permission && <div>
      <h2>Microsoft access</h2>
      <p>Invoice import and Azure usage share the Microsoft Graph application permission <strong>PartnerBilling.Read.All</strong> on <strong>STYRIMP - Partner Center</strong>. It allows billing reads for the entire partner account. If missing, ask a Privileged Role Administrator or Global Administrator to review the request. Grant admin consent applies the whole list and removes unlisted tenant-wide grants. If a required grant cannot be listed, use Microsoft Graph to grant only the billing permission. If an invoice is missing from Microsoft&apos;s list, import it by number.</p>
      <p><a className="summary-link" href={guide} target="_blank" rel="noreferrer">Read the guide</a></p>
    </div>}
    {!status.enabled && <p>Import is off.{hasInvoices ? " Invoices already imported stay available." : ""}</p>}
    {importing && <ImportInvoice revision={status.revision} close={() => setImporting(false)} field={field} busy={busy}
      submit={body => send(() => fetch(sync + "/run", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }),
        `Invoice ${body.invoiceNumber} is queued. STYRIMP checks for due work every minute.`, "Could not queue the invoice. Try again.")} />}
  </section>
}

function SupportLine({ line }: { line: string }) {
  const [feedback, setFeedback] = useState("")
  async function copy() {
    try { await navigator.clipboard.writeText(line); setFeedback("Copied.") }
    catch { setFeedback("Select the line and copy it manually.") }
  }
  return <div className={costs.support}>
    <span className={costs.line}>Support line<code>{line}</code></span>
    <Button variant="outline" onClick={() => void copy()}>Copy line</Button>
    <span role="status">{feedback}</span>
  </div>
}

function ImportInvoice({ revision, close, submit, field, busy }: {
  revision: number; close: () => void; field: string; busy: boolean
  submit: (body: { revision: number; invoiceNumber: string; invoiceDate: string }) => Promise<boolean>
}) {
  const [number, setNumber] = useState("")
  const [issued, setIssued] = useState("")
  const [problem, setProblem] = useState("")
  async function send() {
    const request = importRequest(number, issued, revision)
    if (request.error || !request.body) { setProblem(request.error ?? ""); return }
    setProblem("")
    if (await submit(request.body)) close()
  }
  return <Modal title="Import one invoice" description="Use this for an invoice that Microsoft's list does not show. Find the number and issue date in Partner Center."
    onClose={close} isBusy={busy} dirty={Boolean(number || issued)} footer={<>
      <Button variant="outline" onClick={close} disabled={busy}>Cancel</Button>
      <Button onClick={() => void send()} disabled={busy}>Import invoice</Button>
    </>}>
    <form className={styles.form} onSubmit={event => { event.preventDefault(); void send() }}>
      <label htmlFor={field + "-number"}><span className="field-label">Invoice number</span>
        <Input id={field + "-number"} value={number} onChange={event => setNumber(event.target.value)} maxLength={80} autoComplete="off" spellCheck={false}
          aria-describedby={problem ? field + "-problem" : undefined} aria-invalid={Boolean(problem) || undefined} />
      </label>
      <label htmlFor={field + "-date"}><span className="field-label">Issue date (DD.MM.YYYY)</span>
        <Input id={field + "-date"} value={issued} onChange={event => setIssued(event.target.value)} inputMode="numeric" placeholder="28.11.2026" autoComplete="off" />
      </label>
      {problem ? <p id={field + "-problem"} className="field-error-text" role="alert">{problem}</p>
        : <p className="field-helper-text">Only the last 24 months can be imported. An amendment has its own invoice number.</p>}
    </form>
  </Modal>
}
