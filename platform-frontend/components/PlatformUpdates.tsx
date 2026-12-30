"use client"

import "./platform-updates.css"
import { useEffect, useRef, useState, type FormEvent } from "react"
import { Check, CircleAlert, CircleCheck, Download, RefreshCw } from "lucide-react"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import Modal from "@/components/ui/modal"
import { formatDateTime } from "@/lib/datetime"
import { buildLinks } from "@/lib/navigation"
import SettingsNav from "@/components/SettingsNav"
import { releaseNotes } from "@/lib/release-notes"
import { startingVersion, connectionAge, installationSnapshot, restoreInstallation, measuredDownload, defaultRepository, labels, resultText, tokenError, stages, stage, updateActions, updateBody, updateBusy, type UpdateStatus, type UpdateAction, type Release } from "@/lib/updates"

const base = "/api/v1/admin/updates"
const pendingState = { schedule: "checking", check: "checking", prepare: "preparing", install: "installing", cancel: "preparing", source: "checking" } as const

const snapshotKey = "styrimp-installation"

const megabytes = (value: number) => (value / 1e6).toFixed(1)

function ConnectionAge({ confirmedAt, updating }: { confirmedAt: number; updating: boolean }) {
  const [time, setTime] = useState(Date.now)
  useEffect(() => {
    const timer = setInterval(() => setTime(Date.now()), 5000)
    return () => clearInterval(timer)
  }, [])
  return <p className="update-age">{connectionAge(time - confirmedAt, updating)}</p>
}

function Progress({ status, offline }: { status: UpdateStatus; offline: boolean }) {
  const index = stage(status)
  if (index < 0) return null
  const running = updateBusy(status.state)
  const stopped = status.state === "failed" || status.state === "recovery"
  const overall = `${index} of ${stages.length} steps complete`
  const step = `Step ${index + 1} of ${stages.length}, ${stages[index]}`
  const bytes = measuredDownload(status)
  const activity = bytes ? `${bytes.percent}% · ${megabytes(bytes.done)} of ${megabytes(bytes.total)} MB`
    : offline ? "Waiting for connection" : status.step === "restore" || status.step === "restart" ? "Restoring previous version" : "In progress"
  return <>
    <div className="update-progress">
      <div role="status">{offline ? "Last confirmed · " : stopped ? "Stopped · " : ""}{running || stopped ? step : overall}</div>
      <div role="progressbar" data-stopped={stopped} aria-label="Overall update" aria-valuetext={overall} aria-valuenow={index} aria-valuemax={stages.length}>
        <span style={{ width: `${100 * index / stages.length}%` }} />
      </div>
      {running && <>
        <div className="update-activity">{activity}</div>
        <div role="progressbar" aria-label={stages[index]} aria-valuetext={activity} aria-valuenow={bytes?.percent} data-paused={offline}>
          <span style={bytes ? { width: `${100 * bytes.done / bytes.total}%` } : undefined} />
        </div>
      </>}
    </div>
    <ol className="update-stages" aria-label="Update progress">
      {stages.map((label, i) => <li key={label} aria-current={index === i && running ? "step" : undefined}
        className={index > i ? "update-done" : undefined}>
        <span>{index > i ? <Check size={14} aria-label="Complete" /> : stopped && index === i
          ? <><i aria-hidden="true">×</i><i className="sr-only">Stopped</i></> : i + 1}</span>{label}
      </li>)}
    </ol>
  </>
}

function Notes({ release, repository, installed }: { release: Release; repository: string; installed: boolean }) {
  return <section className="overview-panel">
    <div className="overview-panel-title"><h2>{installed ? "Installed release notes" : "Release notes"} for {release.version}</h2></div>
    <div className="update-notes update-markdown">
      {release.notes.trim() ? <>
        <p className="update-disclaimer">The archive checksum does not cover these notes.</p>
        {releaseNotes(release.notes)}
      </> : <p>No notes were published for this release.</p>}
      {release.notesTruncated && <p>These notes were shortened. <a target="_blank" rel="noopener noreferrer"
        href={`https://github.com/${repository}/releases/tag/v${release.version}`}>Read the full release on GitHub</a></p>}
    </div>
  </section>
}

function SourceForm({ repository, replacing = false, disabled, onConnect, onCancel }: {
  repository: string; replacing?: boolean; disabled: boolean; onConnect: (token: string) => void; onCancel?: () => void
}) {
  const [error, setError] = useState("")
  const input = useRef<HTMLInputElement>(null)
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const token = input.current?.value.trim() ?? ""
    const issue = tokenError(token)
    setError(issue)
    if (issue) return
    event.currentTarget.reset()
    onConnect(token)
  }
  // The token has no field name and the form posts, so a submit before the page is ready can never put it into an address.
  return <form className="update-source" method="post" onSubmit={submit} autoComplete="off">
    <label><span className="field-label">GitHub token</span>
      <Input ref={input} type="password" maxLength={512} autoComplete="new-password" disabled={disabled} required />
    </label>
    <p className="field-helper-text">
      Only the host administrator can change the repository over SSH. Create a <a href="https://github.com/settings/personal-access-tokens/new" target="_blank" rel="noreferrer">fine-grained token on GitHub</a> with
      access to <b>{repository}</b> only and the permission <b>Contents: Read-only</b>. STYRIMP checks it before saving and never shows it again.
    </p>
    {error && <p className="notice-banner notice-banner-error" role="alert">{error}</p>}
    <div className="update-actions">
      <Button type="submit" disabled={disabled}>{replacing ? "Replace token" : "Add token"}</Button>
      {onCancel && <Button type="button" variant="outline" onClick={onCancel}>Cancel</Button>}
    </div>
  </form>
}

export default function PlatformUpdates({ initial, preview = false, disconnected = false, loadedVersion = process.env.STYRIMP_VERSION }: {
  initial: UpdateStatus | null; preview?: boolean; disconnected?: boolean; loadedVersion?: string
}) {
  const [status, setStatus] = useState(initial)
  const [confirm, setConfirm] = useState<Release | null>(null)
  const [editing, setEditing] = useState(false)
  const [disconnecting, setDisconnecting] = useState(false)
  const [error, setError] = useState("")
  const [offline, setOffline] = useState(!initial || disconnected)
  const [pending, setPending] = useState<{ action: UpdateAction; id?: string; since: number } | null>(null)
  const [now, setNow] = useState(Date.now)
  const busy = Boolean(pending || (status && updateBusy(status.state)))
  const installing = pending?.action === "install" || status?.state === "installing"

  useEffect(() => {
    if (preview) return
    try {
      if (!status) {
        const saved = restoreInstallation(sessionStorage.getItem(snapshotKey))
        if (saved) queueMicrotask(() => {
          setStatus(previous => previous ?? saved)
          if (saved.confirmedAt) setNow(saved.confirmedAt)
        })
      } else if (!offline) {
        const snapshot = installationSnapshot(status, now)
        if (snapshot) sessionStorage.setItem(snapshotKey, snapshot)
        else sessionStorage.removeItem(snapshotKey)
      }
    } catch { /* Polling also works when storage is disabled. */ }
  }, [now, offline, preview, status])

  useEffect(() => {
    if (preview || (pending && !pending.id)) return
    const controller = new AbortController()
    let timer: ReturnType<typeof setTimeout>
    const poll = async () => {
      try {
        const response = await fetch(base, { cache: "no-store", signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]) })
        if (!response.ok) throw new Error()
        const next: UpdateStatus = await response.json()
        if (controller.signal.aborted) return
        setOffline(false)
        setNow(Date.now())
        if (!pending || next.requestId === pending.id || next.lastResult?.id === pending.id) {
          setStatus(next)
          setPending(null)
        } else if (Date.now() - pending.since > 60000) {
          setError("The host has not confirmed the request. Check the updater service before trying again.")
          setStatus(next)
          setPending(null)
        }
      } catch {
        if (!controller.signal.aborted) setOffline(true)
      } finally {
        if (!controller.signal.aborted) timer = setTimeout(poll, busy || offline ? 2500 : 30000)
      }
    }
    timer = setTimeout(poll, pending ? 400 : busy || offline ? 2500 : 30000)
    return () => { controller.abort(); clearTimeout(timer) }
  }, [busy, offline, pending, preview])

  async function send(action: UpdateAction, selection = status?.release, token?: string) {
    if (!status || busy) return
    setError("")
    setConfirm(null)
    setEditing(false)
    setDisconnecting(false)
    const since = Date.now()
    if (preview) {
      if (action === "schedule") {
        setStatus({ ...status, automaticChecks: !status.automaticChecks })
        return
      }
      const state = action === "prepare" ? "prepared" : action === "install" ? "installing" : status.release ? "available" : "current"
      if (token !== undefined) {
        setStatus({ ...status, state: token ? "current" : "ready", connected: true, tokenStored: Boolean(token), lastCheck: token ? status.lastCheck : null, message: null, lastResult: null, release: null })
        return
      }
      setStatus({ ...status, state, message: null, lastResult: null, step: state === "installing" ? "build" : null })
      return
    }
    setPending({ action, since })
    try {
      const response = await fetch(`${base}/${action}`, {
        method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
        body: JSON.stringify(action === "schedule" ? { enabled: !status.automaticChecks } : token === undefined ? updateBody(action, selection) : { token }), signal: AbortSignal.timeout(15000),
      })
      const data = await response.json()
      if (response.status !== 202 || !data.requestId) {
        setError(data.message || "The request was not accepted. Refresh the page before trying again.")
        setPending(null)
        return
      }
      setPending({ action, since, id: data.requestId })
    } catch {
      setOffline(true)
      setPending(null)
      setError("The request could not be confirmed. Wait for the console to reconnect before trying again.")
    }
  }

  const staffCheck = <p>The next version requires a staff check confirmed within the last seven days. See <a className="summary-link" href={buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview }).clientSecrets}>App registrations</a>.</p>
  if (!status) return <div className="portal-page-stack">
    <h1 className="page-heading">Platform updates</h1><SettingsNav preview={preview} active="updates" />
    {staffCheck}
    <p role="status">Update status is unavailable. The console will keep trying to reconnect.</p>
  </div>

  const current = pending && pending.action !== "schedule" ? { ...status, state: pendingState[pending.action], message: null } : status
  const { release, lastResult, state } = current
  const failed = state === "failed" || state === "recovery"
  const actions = offline || busy ? [] : updateActions(status, now)
  const repository = current.repository || defaultRepository
  const tokenStored = current.tokenStored ?? current.connected
  const locked = offline || busy || ["prepared", "recovery", "unavailable"].includes(status.state)
  const limited = Boolean(status.retryAt && Date.parse(status.retryAt) > now)
  const unavailable = state === "unavailable" || state === "unconfigured"
  const reload = Boolean(loadedVersion && current.installedVersion && current.installedVersion !== loadedVersion
    && (state === "complete" || state === "current"))
  const installed = current.installedRelease?.version === current.installedVersion ? current.installedRelease : null
  const notes = release || installed
  const from = startingVersion(current)
  const title = pending?.action === "cancel" ? "Discarding release" : state === "failed" && lastResult?.rolledBack
    ? "Update failed and rolled back" : labels[state]
  const detail = offline && installing ? "Connection lost. The update may still be running. This page will reconnect automatically."
    : offline ? "The console is temporarily unavailable. This page will keep trying to reconnect."
    : current.message || (state === "prepared" ? "The archive matches both published checksums. Installation starts only after you confirm."
      : state === "installing" ? "The console will be unavailable briefly. This page will reconnect automatically."
      : state === "current" ? "You have the latest stable release."
      : state === "ready" ? "Check for the latest stable release."
      : state === "available" ? "Download the release to check its contents before installing."
      : state === "complete" ? "The new version is running." : null)
  return <div className="portal-page-stack">
    <header className="portal-page-title">
      <div>
        <h1>Platform updates</h1>
        <div className="autopilot-stats">
          <span>Installed version <b>{current.installedVersion || process.env.STYRIMP_VERSION || "Unavailable"}</b></span>
          <span>Last check (Vienna time) <b>{formatDateTime(current.lastCheck, "Never")}</b></span>
        </div>
      </div>
      {actions.includes("check") && <Button variant={release ? "outline" : "default"} onClick={() => void send("check")}><RefreshCw size={16} aria-hidden="true" />Check for updates</Button>}
    </header>
    <SettingsNav active="updates" preview={preview} />
    {staffCheck}
    {error && !offline && <div className="notice-banner notice-banner-error" role="alert">{error}</div>}
    <section className="overview-panel" aria-label="Release status">
      <div className="update-summary">
        <div role="status" aria-live="polite">
          <h2>{failed || unavailable ? <CircleAlert className={failed ? "state-icon is-error" : "state-icon is-attention"} aria-hidden="true" /> :
            ["current", "prepared", "complete"].includes(state) ? <CircleCheck className="state-icon is-ok" aria-hidden="true" /> : null}
            {title}{release && !installing && !failed ? ` · STYRIMP ${release.version}` : ""}</h2>
          {release && (installing || failed) && <p>{from
            ? <>From <b>{from}</b> to </> : "Target version "}<b>{release.version}</b></p>}
          {state === "failed" && lastResult?.action === "install" && <p>{lastResult.rolledBack
            ? `Version ${current.installedVersion} was restored and passed the readiness check.`
            : `No restore was needed. Version ${current.installedVersion} remains installed.`}</p>}
          {detail && <p>{detail}</p>}
          {limited && <p>Next retry {formatDateTime(current.retryAt)} Vienna time</p>}
        </div>
        <div className="update-actions">
          {actions.includes("prepare") && <Button onClick={() => void send("prepare")}><Download size={16} aria-hidden="true" />Download and check</Button>}
          {actions.includes("cancel") && <Button variant="outline" onClick={() => void send("cancel")}>Discard release</Button>}
          {actions.includes("install") && release && <Button onClick={() => setConfirm(release)}>Install update</Button>}
          {reload && <Button variant="outline" onClick={() => location.reload()}>Reload console</Button>}
        </div>
      </div>
      {offline && <ConnectionAge confirmedAt={now} updating={!!pending || updateBusy(current.state)} />}
      <Progress status={pending && (pending.action === "cancel" || offline) ? status : current} offline={offline} />
      {state === "unconfigured" && <SourceForm repository={repository} disabled={locked || limited}
        onConnect={token => void send("source", null, token)} />}
    </section>
    {notes && notes.releaseId > 0 && <Notes release={notes} repository={repository} installed={!release} />}
    {current.automaticChecks != null && <section className="overview-panel">
      <div className="update-summary">
        <div><h2>Daily update checks</h2>
          <p>STYRIMP checks for releases. Installation always needs your confirmation.</p>
          <p role="status">{pending?.action === "schedule" ? "Saving schedule…" : !current.automaticChecks ? "Daily checks are off."
            : !current.connected ? "Connect GitHub to start checking." : current.state === "prepared" ? "Checks resume after you install or discard the release."
            : current.nextCheck ? `Next check ${formatDateTime(current.nextCheck)} (Vienna time)` : "Checks resume after maintenance."}</p>
        </div>
        <input type="checkbox" className="customers-switch" role="switch" aria-label="Daily update checks"
          checked={current.automaticChecks} onChange={() => void send("schedule")} disabled={offline || busy || status.state === "recovery"} />
      </div>
    </section>}
    {current.connected && <section className="overview-panel">
      <div className="update-summary">
        <div><h2>Update source</h2><p>{repository}</p>
          {status.state === "prepared" && <p>Install or discard the downloaded release before changing access.</p>}
        </div>
        {!editing && <div className="update-actions">
          <Button variant="ghost" disabled={locked || limited} onClick={() => { setEditing(true); setError("") }}>
            {tokenStored ? "Replace token" : "Use a private repository"}
          </Button>
          {tokenStored && <Button variant="ghost" disabled={locked} onClick={() => setDisconnecting(true)}>Remove token</Button>}
        </div>}
      </div>
      {editing && <SourceForm repository={repository} replacing={tokenStored} disabled={locked || limited} onCancel={() => setEditing(false)}
        onConnect={token => void send("source", null, token)} />}
    </section>}
    {lastResult && <section className="overview-panel">
      <div className="overview-panel-title"><h2>Last result</h2><time className="overview-note" dateTime={lastResult.at}>{formatDateTime(lastResult.at)} Vienna time</time></div>
      <div className="update-notes">
        {resultText(lastResult)}
        {state !== "failed" && lastResult.rolledBack && ` Version ${current.installedVersion} was restored and passed the readiness check.`}
        {lastResult.message && lastResult.message !== detail && ` ${lastResult.message}`}
      </div>
    </section>}
    {disconnecting && <Modal title="Remove GitHub token?" description={current.tokenStored == null
      ? "This older host needs a token. Removing it will stop update checks."
      : "STYRIMP will check for updates without a token. Private repositories will no longer be accessible."}
      onClose={() => setDisconnecting(false)}
      footer={<><Button variant="outline" onClick={() => setDisconnecting(false)}>Cancel</Button>
        <Button variant="destructive" onClick={() => void send("source", null, "")}>Remove token</Button></>}>
      <p>You can add a token again at any time.</p>
    </Modal>}
    {confirm && <Modal title={`Install STYRIMP ${confirm.version}?`} description="The partner console and customer portal will be unavailable for several minutes."
      onClose={() => setConfirm(null)}
      footer={<><Button variant="outline" onClick={() => setConfirm(null)}>Cancel</Button>
        <Button onClick={() => void send("install", confirm)}>Confirm installation</Button></>}>
      <p>Ask users to save their work. STYRIMP will build the images, stop the platform and take a backup. If the trial fails, it will restore the previous version.</p>
    </Modal>}
  </div>
}
