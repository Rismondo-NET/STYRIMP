"use client"

import { useCallback, useLayoutEffect, useRef, useState } from "react"
import { Building2 } from "lucide-react"
import SettingsNav from "@/components/SettingsNav"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import { OverlayGuard } from "@/components/ui/overlay-guard"
import { Button } from "@/components/ui/button"
import { DiscardDialog } from "@/components/ui/discard-dialog"
import { useLeaveGuard } from "@/components/ui/useLeaveGuard"
import { useSaveRun } from "@/components/ui/useSaveRun"
import { buildConsoleLinks } from "@/lib/navigation"

type Row = { id: string; name: string; tenantId: string; status: string; number: string | null }
export type Connection = {
  address: string | null; enabled: boolean; allowPrivateAddress: boolean; revision: number
  tokenState: "missing" | "saved" | "unreadable" | "unavailable"; customers: Row[]
}
const status = (row: Row) => row.number ? "Linked" : "Not linked"
const path = "/api/v1/admin/accounting"
const tokenHelp = {
  missing: "No token saved. Enter a token for this address.",
  saved: "Token saved. Leave the field blank to keep it.",
  unreadable: "The saved token cannot be read. Restore the original key or replace the token.",
  unavailable: "Encrypted storage is unavailable. Set up client secret storage first.",
}

export default function AccountingSettings({ initial, preview = false }: { initial: Connection | null; preview?: boolean }) {
  const [saved, setSaved] = useState(initial)
  const [address, setAddress] = useState(initial?.address ?? "")
  const [enabled, setEnabled] = useState(!!initial?.enabled)
  const [allow, setAllow] = useState(!!initial?.allowPrivateAddress)
  const [typed, setTyped] = useState(false)
  const [remove, setRemove] = useState(false)
  const [running, setRunning] = useState<"save" | "check" | "remove" | "link">()
  const busy = Boolean(running)
  const [linkDraft, setLinkDraft] = useState(false)
  const [discarded, setDiscarded] = useState(0)
  const [error, setError] = useState("")
  const [notice, setNotice] = useState("")
  const [feedbackFor, setFeedbackFor] = useState<string>()
  const secret = useRef<HTMLInputElement>(null)
  // The typed token is cleared before its field goes away.
  const tokenField = useCallback((input: HTMLInputElement) => {
    secret.current = input
    return () => { input.value = ""; secret.current = null }
  }, [])
  // Close and Escape on the customer details ask before a typed number is dropped.
  const closing = useRef<HTMLDialogElement>(null)
  const closeDetails = useRef<() => void>(undefined)
  const keepNumber = () => { closeDetails.current = undefined; closing.current?.close() }
  const discardNumber = () => { const close = closeDetails.current; keepNumber(); close?.() }
  const changed = address !== (saved?.address ?? "")
  const dirty = changed || typed || enabled !== saved?.enabled || allow !== saved?.allowPrivateAddress
  const savedRef = useRef(saved)
  useLayoutEffect(() => { savedRef.current = saved }, [saved])
  const release = useCallback(() => setRunning(undefined), [])
  const { start, cancel } = useSaveRun(release)
  const discardEdits = useCallback(() => {
    cancel()
    const saved = savedRef.current
    setAddress(saved?.address ?? "")
    setEnabled(!!saved?.enabled)
    setAllow(!!saved?.allowPrivateAddress)
    setTyped(false)
    if (secret.current) secret.current.value = ""
    // A new key empties the customer number field.
    setDiscarded(count => count + 1)
    closeDetails.current = undefined
    closing.current?.close()
    setRemove(false)
    setError("")
    setNotice("")
  }, [cancel])
  const unsaved = Boolean(saved) && (dirty || linkDraft)
  // A running write holds the page: leaving would cut off the request. A connection check writes nothing.
  const writing = running !== undefined && running !== "check"
  const { dialog, rememberField, keep, discard } = useLeaveGuard(unsaved, writing, discardEdits)
  const canCheck = !!saved?.enabled && saved.tokenState === "saved" && !dirty
  const help = changed && saved?.address ? "Changing the address removes the saved token. Enter a new one or turn off accounting." : tokenHelp[saved?.tokenState ?? "missing"]

  async function change(action: "save" | "check" | "remove" | "link", row?: Row, number?: string | null) {
    if (!saved) return
    setFeedbackFor(row?.id)
    setError("")
    setNotice("")
    const signal = start()
    setRunning(action)
    const check = action === "check"
    const deleting = action === "remove"
    const token = action === "save" ? secret.current?.value || undefined : undefined
    const input = row ? { number } : check ? {} : { address: address || null, enabled: !deleting && enabled, allowPrivateAddress: allow, token, removeToken: deleting }
    try {
      let revision = saved.revision + 1
      if (!preview) {
        const response = await fetch(path + (row ? "/customers/" + encodeURIComponent(row.id) : check ? "/check" : ""), {
          method: check ? "POST" : "PUT", cache: "no-store", headers: { "Content-Type": "application/json" },
          // A write holds the page until it ends, so it must end.
          body: JSON.stringify({ ...input, revision: saved.revision }), signal: check ? undefined : AbortSignal.timeout(15000),
        })
        const result = await response.json()
        if (signal.aborted) return
        if (!response.ok) {
          setError(result.error?.message || result.message || "Reload the settings and try again.")
          return
        }
        revision = result.revision
      } else if (row && number && saved.customers.some(c => c.number === number)) {
        setError("This number is already linked. Check the number and try again.")
        return
      }
      if (check) return setNotice("Connection checked. The service supports invoice reads.")
      if (row) {
        setSaved({ ...saved, revision, customers: saved.customers.map(c => c.id === row.id ? { ...c, number: number ?? null } : c) })
        setNotice(number ? "Customer number linked." : "Customer number unlinked.")
        return
      }
      if (secret.current) secret.current.value = ""
      setTyped(false)
      setEnabled(!deleting && enabled)
      setSaved({ ...saved, address: address || null, enabled: !deleting && enabled, allowPrivateAddress: allow, revision,
        tokenState: token ? "saved" : saved.tokenState === "unavailable" ? "unavailable" : deleting || changed ? "missing" : saved.tokenState })
      setRemove(false)
      setNotice(deleting ? "Token removed. Accounting is off." : "Accounting settings saved.")
    } catch { if (!signal.aborted) setError("Could not confirm the change. Reload the page before trying again.") }
    finally { if (!signal.aborted) setRunning(undefined) }
  }

  return <div className="portal-page-stack billing-page" onFocusCapture={event => rememberField(event.target)}>
    <header className="portal-page-title"><h1 className="page-heading">Accounting</h1></header>
    <SettingsNav active="accounting" preview={preview} />
    {!saved ? <p role="alert" className="empty-panel">Could not read the accounting settings. Reload the page.</p> : <>
      <section className="overview-panel">
        <div className="overview-panel-title"><h2>Read-only connection</h2></div>
        <form method="post" className="customer-panel customer-column" onSubmit={event => { event.preventDefault(); void change("save") }}>
          <div className="customer-grid">
            <div className="customer-column">
              <label className="customer-field"><span className="field-label">Service address</span>
                <input name="address" className="ui-input" type="url" disabled={busy || remove} maxLength={512} required={enabled || typed}
                  placeholder="https://bridge.example.com" value={address} onChange={event => {
                    setAddress(event.target.value)
                    if (secret.current) secret.current.value = ""
                    setTyped(false)
                    setNotice("")
                  }} /></label>
              <label className="customer-field"><span className="field-label">Access token</span>
                <input ref={tokenField} id="accounting-token" className="ui-input" type="password" autoComplete="new-password" maxLength={4096}
                  required={enabled && (changed || saved.tokenState !== "saved")} disabled={busy || remove || saved.tokenState === "unavailable"}
                  onChange={event => setTyped(!!event.target.value)} />
                <span className="field-helper-text">{help}</span></label>
            </div>
            <div className="customers-toggle-list">
              <label className="customers-toggle-row">
                <span>Allow private address<small className="table-secondary-text">Use only for a trusted service on your network.</small></span>
                <input className="customers-switch" type="checkbox" role="switch" disabled={busy || remove} checked={allow} onChange={e => setAllow(e.target.checked)} /></label>
              <label className="customers-toggle-row">
                <span>Read customer invoices<small className="table-secondary-text">Turn this off to stop all accounting reads.</small></span>
                <input className="customers-switch" type="checkbox" role="switch" disabled={busy || remove} checked={enabled} onChange={e => setEnabled(e.target.checked)} /></label>
            </div>
          </div>
          {remove ? <>
            <p>Remove the token and turn off accounting for all customers?</p>
            <div className="billing-row">
              <Button type="button" variant="outline" disabled={busy} onClick={() => setRemove(false)}>Cancel</Button>
              <Button type="button" variant="destructive" disabled={busy} onClick={() => void change("remove")}>Confirm removal</Button>
            </div>
          </> : <div className="billing-row">
            <Button type="submit" disabled={busy || !dirty}>Save settings</Button>
            <Button type="button" variant="outline" disabled={busy || !canCheck} onClick={() => void change("check")}>Check connection</Button>
            {["saved", "unreadable"].includes(saved.tokenState) && <Button type="button" variant="ghost" disabled={busy || dirty}
              onClick={() => setRemove(true)}>Remove token</Button>}
          </div>}
          {!canCheck && !remove && <p className="table-secondary-text">Save the address and token and turn on accounting to check the connection.</p>}
          {!feedbackFor && error && <p role="alert" className="field-error-text">{error}</p>}
          {!feedbackFor && notice && <p role="status">{notice}</p>}
        </form>
      </section>
      <div className="billing-heading"><div><h2>Customer numbers</h2><p>Select a customer to link their exact number. To show invoices in the portal, turn on Invoices in Portal permissions.</p></div></div>
      {!saved.customers.length ? <p className="empty-panel">Add a customer before linking a number.</p> :
        <SettingsInventory<Row> table="accounting" label="Customer numbers" noun="customers" rows={saved.customers} busy={busy}
          guardClose={linkDraft && running !== "link" ? close => { closeDetails.current = close; closing.current?.showModal() } : undefined}
          icon={<Building2 size={20} aria-hidden="true" />} category="Link" status={status} secondary={row => row.status === "active" ? row.tenantId : "Suspended"}
          columns={[
            { key: "customer", label: "Customer", width: 310, min: 160, max: 500, text: row => row.name },
            { key: "number", label: "Customer number", width: 210, min: 140, max: 380, text: row => row.number ?? "Not linked" },
          ]}
          details={row => <LinkNumber key={[row.id, saved.revision, discarded].join()} row={row} busy={busy} preview={preview} draft={setLinkDraft} error={feedbackFor === row.id ? error : ""} notice={feedbackFor === row.id ? notice : ""}
            save={number => change("link", row, number)} />} />}
    </>}
    <DiscardDialog ref={dialog} keep={keep} discard={discard} />
    <DiscardDialog ref={closing} keep={keepNumber} discard={discardNumber} />
  </div>
}

function LinkNumber({ row, busy, preview, draft, error, notice, save }: {
  row: Row; busy: boolean; preview: boolean; draft: (typed: boolean) => void; error: string; notice: string; save: (number: string | null) => Promise<void>
}) {
  const [number, setNumber] = useState("")
  const [confirm, setConfirm] = useState(false)
  useLayoutEffect(() => {
    draft(Boolean(number))
    return () => draft(false)
  }, [draft, number])
  const links = buildConsoleLinks({ variant: "admin", roles: ["Partner.Admin"], customerId: row.id, preview })
  return <section className="customer-column">
    <OverlayGuard busy={busy} dirty={!!number || confirm} />
    <p>Tenant ID <span className="detail-mono">{row.tenantId}</span></p>
    {row.number ? <>
      <p>Customer number <strong>{row.number}</strong></p>
      {confirm ? <>
        <p>Unlink this number? Invoice access will stop immediately.</p>
        <div className="billing-row">
          <Button variant="outline" disabled={busy} onClick={() => setConfirm(false)}>Cancel</Button>
          <Button variant="destructive" disabled={busy} onClick={() => void save(null)}>Confirm unlink</Button>
        </div>
      </> : <Button variant="outline" disabled={busy} onClick={() => setConfirm(true)}>Unlink number</Button>}
    </> : row.status !== "active" ? <p>Reactivate this customer before linking a number.</p> :
      <form className="customer-column" onSubmit={event => { event.preventDefault(); void save(number) }}>
        <label className="customer-field"><span className="field-label">Customer number</span>
          <input className="ui-input" name="number" maxLength={128} required disabled={busy} value={number} onChange={event => setNumber(event.target.value)} /></label>
        <p>Check this number in the accounting system, including any leading zeros. Linking it gives access to that account’s invoices.</p>
        <Button type="submit" disabled={busy}>Link number</Button>
      </form>}
    {error && <p className="field-error-text" role="alert">{error}</p>}
    {notice && <p role="status">{notice}</p>}
    <a className="summary-link" href={links.customer + "#portal-access"}>Open portal access</a>
  </section>
}
