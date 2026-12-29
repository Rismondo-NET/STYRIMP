"use client"

import { useEffect, useState } from "react"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import SettingsNav from "@/components/SettingsNav"
import { generalChange, generalPath, hostError, hostWarning, type GeneralStatus, type GeneralValues } from "@/lib/general-settings"
import styles from "./GeneralSettings.module.css"

const outcomes = {
  applied: "General settings saved.",
  restored: "The console did not become ready. The host restored the previous settings. Check the services before trying again.",
  busy: "The host was busy. Wait for maintenance and device work to finish, then try again.",
  changed: "Settings changed before the host could apply your request. Review the current values before trying again.",
}
const toggles = [
  ["deviceChanges", "Device changes", "Allow authorized users to register, remove and move Autopilot devices in Partner Center."],
  ["backgroundJobs", "Background jobs", "Turning this off pauses scheduled device sync, upload validation and result checks, device moves and email notifications."],
] as const

export default function GeneralSettings({ initial, preview = false }: { initial: GeneralStatus | null; preview?: boolean }) {
  const [status, setStatus] = useState(initial)
  const [edits, setEdits] = useState<GeneralValues | null>(null)
  const [confirm, setConfirm] = useState(false)
  const [error, setError] = useState("")
  const [offline, setOffline] = useState(!initial)
  const [saving, setSaving] = useState(false)
  const [waiting, setWaiting] = useState<{ id?: string; since: number; revision: string | null } | null>(null)
  const busy = Boolean(saving || waiting || status?.pending)
  const disabled = busy || offline || !status?.revision
  const editing = Boolean(edits || confirm)

  useEffect(() => {
    if (preview || saving || (editing && !busy && !offline)) return
    const controller = new AbortController()
    let timer: ReturnType<typeof setTimeout>
    const poll = async () => {
      try {
        const response = await fetch(generalPath, { cache: "no-store",
          signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]) })
        if (!response.ok) throw new Error()
        const next: GeneralStatus = await response.json()
        if (controller.signal.aborted) return
        setOffline(false)
        setStatus(next)
        if (waiting && !next.pending) {
          if (waiting.id ? next.lastResult?.requestId === waiting.id : next.revision !== waiting.revision) {
            setWaiting(null)
          } else if (Date.now() - waiting.since > 60000) {
            setWaiting(null)
            setError("The host did not confirm the change. Review the current values before trying again.")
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
  }, [busy, editing, offline, preview, saving, waiting])

  const header = <><header className="portal-page-title"><div>
    <h1>General</h1>
    {status && <div className="autopilot-stats">
      <span>Console <b>{status.consoleAddress || "Unavailable"}</b></span>
      <span>Version <b>{status.version || process.env.STYRIMP_VERSION || "Unavailable"}</b></span>
      <a href="/third-party-licenses.txt" target="_blank" rel="noreferrer">Third-party licenses</a>
    </div>}
  </div></header><SettingsNav active="general" preview={preview} /></>
  if (!status) return <div className={styles.page}>{header}<p role="status">General settings are unavailable. Retrying automatically.</p></div>

  const values = edits ?? status.values
  const host = values.externalHostname.trim().toLowerCase()
  const changedHost = host !== status.values.externalHostname
  const dirty = changedHost || toggles.some(([key]) => values[key] !== status.values[key])
  const invalid = hostError(host, status.consoleAddress)
  const warning = invalid ? "" : hostWarning(host, status.dnsNames)
  const redirectOrigin = host && !invalid ? "https://" + host : status.consoleAddress
  const change = generalChange(status, { ...values, externalHostname: host })
  const result = status.lastResult?.state
  const notice = status.recovering ? "The host is restoring the previous settings. If this continues, ask the host administrator to check recovery."
    : offline ? "The console is temporarily unavailable. This page will reconnect automatically."
    : busy ? "Applying settings. Keep this page open while the console restarts."
    : !status.revision ? "The settings service is unavailable. Ask the host administrator to check the installation."
    : error || (!edits && result ? outcomes[result] : "")
  const failure = status.recovering || (!offline && !busy && (!status.revision || error || (result && result !== "applied")))

  async function save() {
    if (!status || disabled || !dirty || invalid) return
    setConfirm(false)
    setError("")
    if (preview) {
      setStatus({ ...status, values: change.values, lastResult: { requestId: "preview", state: "applied" } })
      setEdits(null)
      return
    }
    setSaving(true)
    const since = Date.now()
    try {
      const response = await fetch(generalPath, {
        method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
        body: JSON.stringify(change), signal: AbortSignal.timeout(15000),
      })
      const data = await response.json()
      if (response.status !== 202 || !data.requestId) {
        setError(data.message || "Settings could not be saved. Reload the page and try again.")
        return
      }
      setEdits(null)
      setWaiting({ id: data.requestId, since, revision: status.revision })
    } catch {
      setEdits(null)
      setOffline(true)
      setWaiting({ since, revision: status.revision })
    } finally { setSaving(false) }
  }

  return <div className={styles.page}>
    {header}
    {notice && <p className={`notice-banner notice-banner-${failure ? "error" : busy || offline ? "info" : "success"}`} role="status">{notice}</p>}
    <div className={styles.columns}>
      <section className={styles.panel}>
        <h2>Microsoft Entra application proxy</h2>
        <div className={styles.section}>
          <label>External host name
            <input className="ui-input" value={values.externalHostname} disabled={disabled} maxLength={253} autoCapitalize="none"
              spellCheck={false} placeholder="access.example.test" aria-invalid={Boolean(invalid)} aria-describedby="host-hint"
              onChange={event => { setError(""); setEdits({ ...values, externalHostname: event.target.value }) }} />
          </label>
          <p id="host-hint" className={invalid ? "field-error-text" : styles.hint}>
            {invalid || "Leave this empty to use only the console address."}
          </p>
          {warning && <p role="status" className="notice-banner notice-banner-warning">{warning}</p>}
          <dl>
            <dt>Internal URL</dt><dd>{status.consoleAddress ? status.consoleAddress + "/" : "Unavailable"}</dd>
            {host && !invalid && <><dt>External URL</dt><dd>https://{host}/</dd></>}
            <dt>Translate URLs in headers</dt><dd>No. Pass the external host name through to the console.</dd>
            <dt>Web redirect URI for the Entra sign-in app</dt>
            <dd>{redirectOrigin ? redirectOrigin + "/api/auth/callback/azure-ad" : "Unavailable"}</dd>
          </dl>
        </div>
      </section>
      <section className={styles.panel}>
        <h2>Platform operations</h2>
        {toggles.map(([key, title, description]) => <label className={styles.toggle} key={key}>
          <span>{title}<small>{description}</small></span>
          <input type="checkbox" className="customers-switch" role="switch" aria-label={title} checked={values[key]} disabled={disabled}
            onChange={event => { setError(""); setEdits({ ...values, [key]: event.target.checked }) }} />
        </label>)}
        <p className={styles.note}>License purchases are not available.</p>
      </section>
    </div>
    <div className={styles.actions}>
      <Button disabled={disabled || !dirty || Boolean(invalid)} onClick={() => setConfirm(true)}>Save settings</Button>
      {edits && <Button variant="outline" disabled={busy} onClick={() => { setEdits(null); setError("") }}>Discard changes</Button>}
    </div>
    {confirm && <Modal title="Apply general settings" description="The console may be unavailable briefly. This page will reconnect automatically."
      onClose={() => setConfirm(false)} footer={<>
        <Button variant="outline" onClick={() => setConfirm(false)}>Keep editing</Button>
        <Button onClick={() => void save()} disabled={disabled}>Apply settings</Button>
      </>}>
      <div className={styles.changes}>
        {changedHost && <p>{host ? "Set the external host name to " + host + "." : "Remove the external host name."}</p>}
        {changedHost && status.values.externalHostname && <p>Access through {status.values.externalHostname} will stop. Reopen the console at {status.consoleAddress} if you use that address now.</p>}
        {toggles.filter(([key]) => values[key] !== status.values[key]).map(([key, title]) =>
          <p key={key}>{title} will turn {values[key] ? "on" : "off"}.</p>)}
        {change.confirmDeviceChanges && <p className="notice-banner notice-banner-warning">
          Authorized users will be able to register, remove and move devices of real customers in Partner Center.
        </p>}
      </div>
    </Modal>}
  </div>
}
