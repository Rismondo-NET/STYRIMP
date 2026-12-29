"use client"

import { useEffect, useRef, useState, type FormEvent } from "react"
import { Check, CircleAlert, CircleCheck, Download, RefreshCw } from "lucide-react"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import Modal from "@/components/ui/modal"
import { formatDateTime } from "@/lib/datetime"
import SettingsNav from "@/components/SettingsNav"
import { defaultRepository, labels, resultText, tokenError, stages, stage, updateActions, updateBody, updateBusy, type UpdateStatus, type UpdateAction, type Release } from "@/lib/updates"

const base = "/api/v1/admin/updates"
const pendingState = { schedule: "checking", check: "checking", prepare: "preparing", install: "installing", cancel: "preparing", source: "checking" } as const

function Progress({ status }: { status: UpdateStatus }) {
  const index = stage(status)
  if (index < 0) return null
  return <ol className="update-stages" aria-label="Update progress">
    {stages.map((label, i) => <li key={label} aria-current={index === i && updateBusy(status.state) ? "step" : undefined}
      className={index > i ? "update-done" : undefined}>
      <span>{index > i ? <Check size={14} aria-label="Complete" /> : i + 1}</span>{label}
    </li>)}
  </ol>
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

export default function PlatformUpdates({ initial, preview = false }: { initial: UpdateStatus | null; preview?: boolean }) {
  const [status, setStatus] = useState(initial)
  const [confirm, setConfirm] = useState<Release | null>(null)
  const [editing, setEditing] = useState(false)
  const [disconnecting, setDisconnecting] = useState(false)
  const [error, setError] = useState("")
  const [offline, setOffline] = useState(!initial)
  const [pending, setPending] = useState<{ action: UpdateAction; id?: string; since: number } | null>(null)
  const [now, setNow] = useState(Date.now)
  const busy = Boolean(pending || (status && updateBusy(status.state)))
  const installing = pending?.action === "install" || status?.state === "installing"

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

  if (!status) return <div className="portal-page-stack">
    <h1 className="page-heading">Platform updates</h1><SettingsNav preview={preview} active="updates" />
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
  const title = pending?.action === "cancel" ? "Discarding release" : state === "failed" && lastResult?.rolledBack
    ? "Update failed and rolled back" : labels[state]
  const detail = offline && installing ? "The update is in progress. This page will reconnect when the console restarts."
    : offline ? "The console is temporarily unavailable. This page will keep trying to reconnect."
    : current.message || (state === "prepared" ? "The archive matches both published checksums. Installation starts only after you confirm."
      : state === "installing" ? "The console will be unavailable briefly. This page will reconnect automatically."
      : state === "current" ? "You have the latest stable release."
      : state === "ready" ? "Check for the latest stable release."
      : state === "available" ? "Download the release to check its contents before installing."
      : state === "complete" ? "The new version is running. Reload the console to use it." : null)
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
    {error && !offline && <div className="notice-banner notice-banner-error" role="alert">{error}</div>}
    <section className="overview-panel" aria-label="Release status">
      <div className="update-summary">
        <div role="status" aria-live="polite">
          <h2>{failed || unavailable ? <CircleAlert className={failed ? "state-icon is-error" : "state-icon is-attention"} aria-hidden="true" /> :
            ["current", "prepared", "complete"].includes(state) ? <CircleCheck className="state-icon is-ok" aria-hidden="true" /> : null}
            {title}{release && !failed ? ` · STYRIMP ${release.version}` : ""}</h2>
          {detail && <p>{detail}</p>}
          {limited && <p>Next retry {formatDateTime(current.retryAt)} Vienna time</p>}
        </div>
        <div className="update-actions">
          {actions.includes("prepare") && <Button onClick={() => void send("prepare")}><Download size={16} aria-hidden="true" />Download and check</Button>}
          {actions.includes("cancel") && <Button variant="outline" onClick={() => void send("cancel")}>Discard release</Button>}
          {actions.includes("install") && release && <Button onClick={() => setConfirm(release)}>Install update</Button>}
          {state === "complete" && <Button variant="outline" onClick={() => location.reload()}>Reload console</Button>}
        </div>
      </div>
      <Progress status={current} />
      {state === "unconfigured" && <SourceForm repository={repository} disabled={locked || limited}
        onConnect={token => void send("source", null, token)} />}
    </section>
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
    {release && <section className="overview-panel">
      <div className="overview-panel-title"><h2>Release notes for {release.version}</h2></div>
      <p className="update-notes">{release.notes || "No notes were published for this release."}</p>
    </section>}
    {lastResult && <section className="overview-panel">
      <div className="overview-panel-title"><h2>Last result</h2><time className="overview-note" dateTime={lastResult.at}>{formatDateTime(lastResult.at)} Vienna time</time></div>
      <div className="update-notes">
        {resultText(lastResult)}
        {lastResult.rolledBack && ` Version ${current.installedVersion} was restored and passed the readiness check.`}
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
