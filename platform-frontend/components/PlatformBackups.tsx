"use client"

import { useEffect, useState, type FormEvent } from "react"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Badge } from "@/components/ui/badge"
import SettingsNav from "@/components/SettingsNav"
import { formatDateTime } from "@/lib/datetime"
import { sourceLink } from "@/lib/source"
import { backupMessages, backupSize, backupStamp, validSchedule, type BackupStatus, type BackupValues } from "@/lib/backups"
import styles from "./GeneralSettings.module.css"

const guide = sourceLink(process.env.STYRIMP_VERSION || "").replace("/tree/", "/blob/") + "/docs/GETTING-STARTED.md#test-a-restore"
const base = "/api/v1/admin/backups"

export default function PlatformBackups({ initial, preview = false }: { initial: BackupStatus | null; preview?: boolean }) {
  const [status, setStatus] = useState(initial)
  const [offline, setOffline] = useState(!initial)
  const [request, setRequest] = useState<{ id?: string; since: number } | null>(null)
  const [error, setError] = useState("")
  const [notice, setNotice] = useState("")
  const busy = Boolean(request || status?.pending)

  useEffect(() => {
    if (preview || (request && !request.id)) return
    const controller = new AbortController()
    let timer: ReturnType<typeof setTimeout>
    async function poll() {
      try {
        const response = await fetch(base, { cache: "no-store", signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]) })
        if (!response.ok) throw new Error()
        const next: BackupStatus = await response.json()
        if (controller.signal.aborted) return
        setStatus(next)
        setOffline(false)
        if (request && next.lastResult?.requestId === request.id && next.lastResult) {
          const result = next.lastResult.state
          if (result === "saved" || result === "verified") setNotice(backupMessages[result])
          else setError(backupMessages[result])
          setRequest(null)
        } else if (request && !next.pending && Date.now() - request.since > 60000) {
          setRequest(null)
          setError("The host did not confirm the request. Check the latest result before trying again.")
        }
      } catch {
        if (!controller.signal.aborted) setOffline(true)
      } finally {
        if (!controller.signal.aborted) timer = setTimeout(poll, busy || offline ? 2500 : 30000)
      }
    }
    timer = setTimeout(poll, request ? 500 : busy || offline ? 2500 : 30000)
    return () => { controller.abort(); clearTimeout(timer) }
  }, [busy, offline, preview, request])

  async function send(values: BackupValues | null) {
    if (!status || offline || busy) return
    setNotice("")
    setError("")
    if (values && !validSchedule(values)) {
      setError("Enter a Vienna time as HH:MM and keep between 1 and 90 backups.")
      return
    }
    const since = Date.now()
    if (preview) {
      const at = new Date(since).toISOString()
      const result = { requestId: "preview", at, state: values ? "saved" as const : "verified" as const }
      const entry = { at, sizeBytes: 120000000, verified: true }
      setStatus({ ...status, revision: at, lastResult: result, values: values ?? status.values,
        ...(!values && { lastRun: result, backups: [entry, ...status.backups], total: status.total + 1 }) })
      setNotice(backupMessages[result.state])
      return
    }
    setRequest({ since })
    try {
      const response = await fetch(base, { method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ revision: status.revision, values }), signal: AbortSignal.timeout(15000) })
      const data = await response.json()
      if (response.status !== 202 || !data.requestId) {
        setError(data.message || "The host declined the request. Refresh the page and try again.")
        setRequest(null)
        return
      }
      setRequest({ id: data.requestId, since })
    } catch {
      setRequest(null)
      setOffline(true)
      setError("The request could not be confirmed. Check the latest result before trying again.")
    }
  }

  function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const form = new FormData(event.currentTarget)
    void send({ enabled: form.has("enabled"), time: String(form.get("time")), keep: Number(form.get("keep")) })
  }

  const disabled = busy || offline
  const last = status?.lastRun
  return <div className={styles.page}>
    <header className="portal-page-title">
      <div><h1>Backups</h1>
        {status && <div className="autopilot-stats"><span>Free disk space <b>{backupSize(status.freeBytes)}</b></span>
          <span>Last result <b>{last ? `${formatDateTime(last.at)} Vienna time · ${backupMessages[last.state]}` : "No recorded backup run"}</b></span>
        </div>}
      </div>
      <Button disabled={disabled || status?.lowSpace} onClick={() => void send(null)}>Back up now</Button>
    </header>
    <SettingsNav active="backups" preview={preview} />
    {offline && <div className="notice-banner notice-banner-error" role="alert">Backup status is unavailable. The console will retry automatically.</div>}
    {error && <div className="notice-banner notice-banner-error" role="alert">{error}</div>}
    {status?.lowSpace && <div className="notice-banner notice-banner-warning" role="alert">{backupMessages.space}</div>}
    {busy ? <p role="status">Waiting for the host to finish the backup request…</p>
      : notice && <div className="notice-banner notice-banner-success" role="status">{notice}</div>}
    {status && <div className={styles.columns}>
      <form className={styles.panel} onSubmit={save} key={JSON.stringify(status.values)}>
        <h2>Backup schedule</h2>
        <label className={styles.toggle}><span>Daily backup
          <small>{status.values.enabled ? `Runs at ${status.values.time} Vienna time.` : "Daily backups are off. You can still back up now."}</small>
        </span><input type="checkbox" className="customers-switch" role="switch" name="enabled" aria-label="Daily backup"
          defaultChecked={status.values.enabled} disabled={disabled} /></label>
        <div className={styles.section}>
          <label>Vienna time (24-hour)<Input type="text" placeholder="HH:MM" pattern="([01][0-9]|2[0-3]):[0-5][0-9]" maxLength={5} name="time" required defaultValue={status.values.time} disabled={disabled} /></label>
          <label>Backups to keep<Input type="number" min={1} max={90} required name="keep" defaultValue={status.values.keep} disabled={disabled} /></label>
          <p className={styles.hint}>Keep 1 to 90 verified backups. After each successful backup, STYRIMP removes older verified sets. The limit covers manual and scheduled backups.</p>
          <div className={styles.actions}><Button variant="outline" type="submit" disabled={disabled}>Save settings</Button></div>
        </div>
      </form>
      <section className={styles.panel}>
        <h2>Existing backups</h2>
        {status.backups.length ? <div className="table-wrap">
          <table className={`ui-table ${styles.backups}`} aria-label="Existing backups">
            <thead><tr><th>Date (Vienna time)</th><th>Size</th><th>Verification</th></tr></thead>
            <tbody>{status.backups.map(row => <tr key={row.at}>
              <td>{formatDateTime(row.at)}
                <span className="table-secondary-text">File stamp (UTC) <code>{backupStamp(row.at)}</code></span>
              </td>
              <td>{backupSize(row.sizeBytes)}</td>
              <td><Badge variant={row.verified ? "success" : "neutral"}>{row.verified ? "Verified" : "Unverified"}</Badge></td>
            </tr>)}</tbody>
          </table>
        </div> : <p className={styles.note}>No backups found. Select Back up now to create the first backup.</p>}
        {status.total > status.backups.length && <p className={styles.note}>Showing the latest {status.backups.length} of {status.total} backups.</p>}
        <p className={styles.note}>Backups stay on the host. See <a className="summary-link" href={guide} target="_blank" rel="noreferrer">Test a restore</a> before restoring a verified backup.</p>
      </section>
    </div>}
  </div>
}
