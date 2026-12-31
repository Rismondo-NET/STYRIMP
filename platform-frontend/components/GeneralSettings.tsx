"use client"

import { staffLogin } from "@/lib/sign-in-return"
import { useCallback, useEffect, useState } from "react"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { DiscardDialog } from "@/components/ui/discard-dialog"
import { useLeaveGuard } from "@/components/ui/useLeaveGuard"
import { useSaveRun } from "@/components/ui/useSaveRun"
import { formDiffers, rebase } from "@/lib/unsaved"
import SettingsNav from "@/components/SettingsNav"
import { customerRedirects, generalChange, generalPath, hostError, hostWarning, type GeneralStatus, type GeneralValues } from "@/lib/general-settings"
import styles from "./GeneralSettings.module.css"

const outcomes = {
  customerDns: "The customer host name did not resolve. Check its DNS record and try again.",
  certificate: "The certificate does not cover the console and customer host names. Check Settings > Certificate and try again.",
  applied: "General settings saved.",
  restored: "The console did not become ready. The host restored the previous settings. Check the services before trying again.",
  busy: "The host was busy. Wait for maintenance and device work to finish, then try again.",
  changed: "Settings changed before the host could apply your request. Review the current values before trying again.",
}
const toggles = [
  ["deviceChanges", "Device changes", "Allow authorized users to register, remove and move Autopilot devices in Partner Center."],
  ["backgroundJobs", "Background jobs", "Turning this off pauses scheduled device sync, upload validation and result checks, device moves and email notifications."],
] as const

const unconfirmed = "The host did not confirm the change. Review the current values before trying again."

// Read only when a save starts, never while rendering.
const startedAt = () => Date.now()

export default function GeneralSettings({ initial, preview = false }: { initial: GeneralStatus | null; preview?: boolean }) {
  const [status, setStatus] = useState(initial)
  // edits: only the fields changed here. Every other field shows the latest read, also when a save is tried again.
  // settled: the values of the last read with no change pending. While one is pending, the host may still restore
  // the old values, so the reported ones decide nothing about the edits.
  const [{ edits, settled }, setInput] = useState<{ edits: Partial<GeneralValues>; settled?: GeneralValues }>(
    { edits: {}, settled: initial?.pending ? undefined : initial?.values })
  const clearEdits = useCallback(() => setInput(input => ({ ...input, edits: {} })), [])
  const [confirm, setConfirm] = useState(false)
  const [error, setError] = useState("")
  const [offline, setOffline] = useState(!initial)
  const [saving, setSaving] = useState(false)
  const [waiting, setWaiting] = useState<{ id?: string; since: number; revision: string | null; values: GeneralValues } | null>(null)
  // The sign-in ended while the host worked on a change.
  const [ended, setEnded] = useState<"accepted" | "unconfirmed">()
  const busy = !ended && Boolean(saving || waiting || status?.pending)
  const disabled = busy || offline || !status?.revision
  const recovering = Boolean(status?.recovering)
  const dirty = Boolean(settled && formDiffers({ ...settled, ...edits }, settled))
  // What counts as unchanged is no edit: the status is read on, and such a field follows it.
  const editing = dirty || confirm
  const release = useCallback(() => setSaving(false), [])
  const { start, cancel } = useSaveRun(release)
  const discardEdits = useCallback(() => { cancel(); clearEdits(); setConfirm(false); setError("") }, [cancel, clearEdits])
  // The page is held while the request is out. A change the host accepted goes on without this page. Without an
  // answer it may never have arrived, so leaving asks as usual.
  const { dialog, rememberField, keep, discard } = useLeaveGuard(dirty && !waiting?.id, saving, discardEdits)

  function adopt(next: GeneralStatus) {
    setStatus(next)
    if (next.pending) return
    setInput(({ edits, settled }) => {
      if (!settled) return { edits, settled: next.values }
      const typed = rebase({ ...settled, ...edits }, settled, next.values)
      return { settled: next.values, edits: Object.fromEntries(Object.entries(edits).filter(([key]) =>
        typed[key as keyof GeneralValues] !== next.values[key as keyof GeneralValues])) }
    })
  }

  useEffect(() => {
    if (preview || saving || ended || (editing && !busy && !offline && !recovering)) return
    const controller = new AbortController()
    let timer: ReturnType<typeof setTimeout>
    let refused = 0
    const poll = async () => {
      try {
        const response = await fetch(generalPath, { cache: "no-store",
          signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]) })
        if (response.status === 401 && waiting) {
          // The session cookie can change with the addresses, and change back if the host restores them.
          // Leaving for the sign-in page would drop the input without a question.
          if (++refused === 5) {
            setEnded(waiting.id ? "accepted" : "unconfirmed")
            setWaiting(null)
            setOffline(false)
          }
          return
        }
        refused = 0
        if (!response.ok) throw new Error()
        const next: GeneralStatus = await response.json()
        if (controller.signal.aborted) return
        setOffline(false)
        adopt(next)
        if (waiting && !next.pending) {
          if (waiting.id ? next.lastResult?.requestId === waiting.id : next.revision !== waiting.revision) {
            setWaiting(null)
            const result = next.lastResult?.requestId === waiting.id ? next.lastResult?.state : undefined
            if (result === "applied" || !formDiffers(waiting.values, next.values)) clearEdits()
            else setError(result ? outcomes[result] : unconfirmed)
          } else if (Date.now() - waiting.since > 60000) {
            setWaiting(null)
            setError(unconfirmed)
          }
        }
      } catch {
        if (!controller.signal.aborted) setOffline(true)
      } finally {
        if (!controller.signal.aborted) timer = setTimeout(poll, busy || offline ? 2500 : 30000)
      }
    }
    timer = setTimeout(poll, busy || offline ? 1500 : 30000)
    return () => { controller.abort(); clearTimeout(timer) }
  }, [busy, clearEdits, editing, ended, offline, preview, recovering, saving, waiting])

  const header = <><header className="portal-page-title"><div>
    <h1>General</h1>
    {status && <div className="autopilot-stats">
      <span>Console <b>{status.consoleAddress || "Unavailable"}</b></span>
      <span>Version <b>{status.version || process.env.STYRIMP_VERSION || "Unavailable"}</b></span>
      <a href="/third-party-licenses.txt" target="_blank" rel="noreferrer">Third-party licenses</a>
    </div>}
  </div></header><SettingsNav active="general" preview={preview} /></>
  if (!status) return <div className={styles.page}>{header}<p role="status">General settings are unavailable. Retrying automatically.</p></div>

  const values = { ...status.values, ...edits }
  const host = values.externalHostname.trim().toLowerCase()
  const customer = (values.customerHostname ?? "").trim().toLowerCase()
  const changedHost = host !== status.values.externalHostname
  const changedCustomer = customer !== (status.values.customerHostname ?? "")
  const externalError = hostError(host, status.consoleAddress)
  const customerError = hostError(customer, status.consoleAddress) ||
    (customer && customer === host ? "Choose a name different from the external host." : "")
  const invalid = externalError || customerError
  const previewSettings = { ...status, values: { ...values,
    externalHostname: externalError ? "" : host, customerHostname: customerError ? "" : customer } }
  const staffRedirects = customerRedirects(previewSettings, true)
  const portalRedirects = customerRedirects(previewSettings)
  const change = generalChange(status, { ...values, externalHostname: host, customerHostname: customer })
  const result = status.lastResult?.state
  const notice = ended ? "Your sign-in has ended. " +
      (ended === "accepted" ? "The host accepted your change, and it may already be applied."
        : "The console did not confirm your change. It may already be applied.") +
      " Copy anything you still need, then sign in again and check the current values."
    : status.recovering ? "The host is restoring the previous settings. If this continues, ask the host administrator to check recovery."
    : offline ? "The console is temporarily unavailable. This page will reconnect automatically."
    : busy ? "Applying settings. Keep this page open while the console restarts."
    : !status.revision ? "The settings service is unavailable. Ask the host administrator to check the installation."
    : error || (!dirty && result ? outcomes[result] : "")
  const failure = ended || status.recovering || (!offline && !busy && (!status.revision || error || (result && result !== "applied")))

  function edit<K extends keyof GeneralValues>(key: K, value: GeneralValues[K]) {
    setError("")
    setInput(input => ({ ...input, edits: { ...input.edits, [key]: value } }))
  }

  async function save() {
    if (!status || disabled || ended || !dirty || invalid) return
    setConfirm(false)
    setError("")
    if (preview) {
      adopt({ ...status, values: change.values, lastResult: { requestId: "preview", state: "applied" } })
      clearEdits()
      return
    }
    const signal = start()
    setSaving(true)
    const since = startedAt()
    try {
      const response = await fetch(generalPath, {
        method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
        body: JSON.stringify(change), signal: AbortSignal.timeout(15000),
      })
      const data = await response.json()
      if (signal.aborted) return
      if (response.status !== 202 || !data.requestId) {
        setError(data.message || "Settings could not be saved. Reload the page and try again.")
        return
      }
      setWaiting({ id: data.requestId, since, revision: status.revision, values: change.values })
    } catch {
      // An ended sign-in has cancelled the save: the request never reached the console, so nothing is waited for.
      if (signal.aborted) return
      setOffline(true)
      setWaiting({ since, revision: status.revision, values: change.values })
    } finally { if (!signal.aborted) setSaving(false) }
  }

  return <div className={styles.page} onFocusCapture={event => rememberField(event.target)}>
    {header}
    {notice && <p className={`notice-banner notice-banner-${failure ? "error" : busy || offline ? "info" : "success"}`} role="status">
      {notice}{ended && <><br /><a className="summary-link" href={staffLogin}>Sign in again</a></>}
    </p>}
    <div className={styles.columns}>
      <section className={styles.panel}>
        <h2>Portal addresses</h2>
        <div className={styles.section}>
          <label>External host name
            <input className="ui-input" value={values.externalHostname} disabled={disabled} maxLength={253} autoCapitalize="none"
              spellCheck={false} placeholder="access.example.test" aria-invalid={Boolean(externalError)} aria-describedby="host-hint"
              onChange={event => edit("externalHostname", event.target.value)} />
          </label>
          <p id="host-hint" className={externalError ? "field-error-text" : styles.hint}>
            {externalError || "Optional administration address for Microsoft Entra application proxy."}
          </p>
          <label>Customer host name
            <input className="ui-input" value={values.customerHostname ?? ""} disabled={disabled} maxLength={253} autoCapitalize="none"
              spellCheck={false} placeholder="customers.example.test" aria-invalid={Boolean(customerError)} aria-describedby="customer-hint"
              onChange={event => edit("customerHostname", event.target.value)} />
          </label>
          <p id="customer-hint" className={customerError ? "field-error-text" : styles.hint}>
            {customerError || "Optional address for customers only. Clear it to use the shared address."}
          </p>
          {!invalid && !status.automatic && [host, customer].map(name => name && hostWarning(name, status.dnsNames) &&
            <p key={name} role="status" className="notice-banner notice-banner-warning">{name} · {hostWarning(name, status.dnsNames)}</p>)}
          <dl>
            {host && !externalError && <><dt>External URL</dt><dd>https://{host}/</dd>
              <dt>Translate URLs in headers</dt><dd>No. Pass the external host name through to the console.</dd></>}
            {staffRedirects.length > 0 && <><dt>Web redirect URIs for STYRIMP - MSP</dt>
              {staffRedirects.map(uri => <dd key={uri}>{uri}</dd>)}
              <dt>Web redirect URIs for STYRIMP - Customer Portal, if enabled</dt>
              {portalRedirects.map(uri => <dd key={uri}>{uri}</dd>)}</>}
          </dl>
        </div>
      </section>
      <section className={styles.panel}>
        <h2>Platform operations</h2>
        {toggles.map(([key, title, description]) => <label className={styles.toggle} key={key}>
          <span>{title}<small>{description}</small></span>
          <input type="checkbox" className="customers-switch" role="switch" aria-label={title} checked={values[key]} disabled={disabled}
            onChange={event => edit(key, event.target.checked)} />
        </label>)}
        <p className={styles.note}>License purchases are not available.</p>
      </section>
    </div>
    <div className={styles.actions}>
      <Button disabled={disabled || Boolean(ended) || !dirty || Boolean(invalid)} onClick={() => setConfirm(true)}>Save settings</Button>
      <Button variant="outline" disabled={busy || !dirty} onClick={discardEdits}>Cancel</Button>
    </div>
    {confirm && <Modal title="Apply general settings" description="The console may be unavailable briefly. This page will reconnect automatically."
      onClose={() => setConfirm(false)} footer={<>
        <Button variant="outline" onClick={() => setConfirm(false)}>Keep editing</Button>
        <Button onClick={() => void save()} disabled={disabled}>Apply settings</Button>
      </>}>
      <div className={styles.changes}>
        {Boolean(customer) !== Boolean(status.values.customerHostname) && <p>Sign in again after the host switches session cookies.</p>}
        {changedCustomer && <p>{customer ? "Use " + customer + " for customer access and email links." : "Remove the customer address and use the shared address for customer links."}</p>}
        {changedCustomer && status.values.customerHostname && <p>Access through {status.values.customerHostname} will stop.</p>}
        {changedHost && <p>{host ? "Set the external host name to " + host + "." : "Remove the external host name."}</p>}
        {changedHost && status.values.externalHostname && <p>Access through {status.values.externalHostname} will stop. Reopen the console at {status.consoleAddress} if you use that address now.</p>}
        {toggles.filter(([key]) => values[key] !== status.values[key]).map(([key, title]) =>
          <p key={key}>{title} will turn {values[key] ? "on" : "off"}.</p>)}
        {change.confirmDeviceChanges && <p className="notice-banner notice-banner-warning">
          Authorized users will be able to register, remove and move devices of real customers in Partner Center.
        </p>}
      </div>
    </Modal>}
    <DiscardDialog ref={dialog} keep={keep} discard={discard} />
  </div>
}
