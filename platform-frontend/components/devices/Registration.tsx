import { useEffect, useImperativeHandle, useMemo, useRef, useState, useSyncExternalStore, type Ref } from "react"
import { CheckCircle2, ChevronDown, Expand, Minimize2, Plus, ScanLine, Undo2, Upload } from "lucide-react"
import Modal from "@/components/ui/modal"
import { Button } from "@/components/ui/button"
import { useBusy } from "@/lib/busy"
import { formatDateTime } from "@/lib/datetime"
import { notConfirmed, retrySeconds } from "@/lib/autopilot-operations"
import { registrationDrafts } from "@/lib/registration-drafts"
import { blank, decodeCsv, editRow, insertRows, maxBytes, maxRows, refusals, registrationCsv, validate, type Field, type Mode, type Row } from "@/lib/registration"
import type { ApiErrorResponse, AutopilotDeviceGroup, AutopilotTrackedWriteResponse } from "@/types/autopilot"
import { RegistrationGrid } from "./RegistrationGrid"
import styles from "./registration.module.css"

export const NEW_GROUP = "//new"
export type Launcher = { open: (id?: string) => void }
type Props = {
  ref: Ref<Launcher>
  /** Customer and user. An unsent draft is kept under this key only. */
  draftKey: string
  groups: AutopilotDeviceGroup[]
  customer?: string
  create: boolean
  upload: boolean
  enabled: boolean
  request: typeof fetch
  base: string
  loading: boolean
  refresh: () => Promise<boolean | undefined>
  uncertain: () => void
  operations?: (id: string) => void
}
const modes = { serial: "Serial + manufacturer + model", hardwareHash: "Hardware hash", windowsProductId: "Windows product ID" }
const initial = () => [blank("serial")]

export function Registration({ ref, draftKey, groups, customer, create, upload, enabled, loading, request, base, refresh, uncertain, operations }: Props) {
  // Read once by the initial values below and not held, so finished and discarded rows can be freed.
  const kept = () => registrationDrafts.get(draftKey)?.draft
  const [open, setOpen] = useState(false)
  const [wide, setWide] = useState(false)
  const [target, setTarget] = useState(() => kept()?.target ?? "")
  const [name, setName] = useState(() => kept()?.name ?? "")
  const [pending, setPending] = useState<string>()
  const [clear, setClear] = useState(false)
  const [mode, setMode] = useState<Mode>(() => kept()?.mode ?? "serial")
  const [reuse, setReuse] = useState(() => kept()?.reuse ?? true)
  const [rows, setRows] = useState<Row[]>(() => kept()?.rows ?? initial())
  const [undo, setUndo] = useState(() => kept()?.undo)
  const [focus, setFocus] = useState<{ index: number; field?: Field } | null>(null)
  const [error, setError] = useState("")
  const [retryAt, setRetryAt] = useState(() => kept()?.retryAt ?? 0)
  const [ignoredUser, setIgnoredUser] = useState(false)
  const [notice, setNotice] = useState("")
  const [unknown, setUnknown] = useState(() => kept()?.unknown ?? false)
  const [working, setWorking] = useState(false)
  const [result, setResult] = useState<{ id: string; summary: string; completed: boolean }>()
  const [templates, setTemplates] = useState(false)
  const file = useRef<HTMLInputElement>(null)
  const locked = useRef(false)
  // A sign-out or an ended sign-in starts a new session. The store refuses what this editor writes after that.
  const [session] = useState(registrationDrafts.session)
  // The store owns a request in progress, so an editor that was opened again knows about it too.
  const entry = useSyncExternalStore(registrationDrafts.subscribe, () => registrationDrafts.get(draftKey), () => undefined)
  const sending = Boolean(entry?.sending)
  const busy = working || sending
  useBusy(busy)

  const checks = useMemo(() => validate(rows), [rows])
  const complete = checks.filter(check => check?.message === "").length
  const fix = checks.filter(check => check?.message).length
  const hasRows = Boolean(complete + fix)
  const dirty = Boolean(hasRows || name || undo || unknown)
  const creating = target === NEW_GROUP
  const groupName = name.trim()
  const duplicate = creating && groupName && groups.some(group =>
    [group.deviceGroupId, group.deviceGroupName].some(value => value.trim().toLowerCase() === groupName.toLowerCase()))
  const group = groups.find(item => item.deviceGroupId === target)
  const destination = creating ? groupName || "New device group" : group?.deviceGroupName || "Choose a group"
  const valid = creating ? create && Boolean(groupName) && !duplicate : upload && Boolean(group)
  const ready = !retryAt && enabled && valid && complete > 0 && !fix && !busy && !unknown

  useEffect(() => {
    if (!retryAt) return
    const timer = window.setTimeout(() => setRetryAt(0), Math.max(0, retryAt - Date.now()))
    return () => window.clearTimeout(timer)
  }, [retryAt])

  // The page is rebuilt for every customer. The unsent draft waits in the store for this one.
  // Right after a switch the groups are still loading. The button keeps the name it had meanwhile.
  const label = target && !creating && !group ? kept()?.label ?? destination : destination
  const draft = { label, target, name, mode, reuse, rows, undo, unknown, retryAt }
  useEffect(() => registrationDrafts.keep(session, draftKey, dirty ? draft : undefined))

  function reset() {
    setRows(initial()); setUndo(undefined); setName(""); setMode("serial"); setTarget(""); setReuse(true); setWide(false)
    setNotice(""); setError(""); setFocus(null); setIgnoredUser(false)
  }

  // The answer of a request, also one that another editor of this draft sent.
  const answer = entry?.answer
  const [taken, setTaken] = useState<symbol>()
  if (answer && answer.id !== taken) {
    setTaken(answer.id)
    const next = answer.draft
    setError(answer.error ?? "")
    if (next) {
      setRows(next.rows); setUndo(next.undo); setUnknown(next.unknown); setRetryAt(next.retryAt)
      if (answer.row !== undefined) setFocus({ index: answer.row })
    } else {
      reset(); setResult(answer.result); setOpen(true)
    }
  }
  useEffect(() => {
    if (!answer) return
    registrationDrafts.read(session, draftKey)
    if (answer.draft?.unknown) uncertain()
    else if (!answer.draft) void refresh()
  })

  function choose(id: string) {
    if (id === target) return
    if (hasRows || undo || name) setPending(id)
    else { setTarget(id); setError("") }
  }

  useImperativeHandle(ref, () => ({
    open(id) {
      if (!dirty) {
        reset()
        setTarget(id ?? (upload && groups.length === 1 ? groups[0].deviceGroupId : ""))
      } else if (id !== undefined && !unknown && !sending) choose(id)
      setOpen(true)
    },
  }))

  function close() {
    if (busy) return
    setOpen(false); setResult(undefined); setPending(undefined); setClear(false); setTemplates(false)
  }

  function replace(next: Row[], label = "") {
    setUndo(label ? { rows, label } : undefined)
    setRows(next); setError(""); setNotice("")
  }

  function add(count: number, nextMode = mode, index = rows.length) {
    if (rows.length + count > maxRows) { setError("Use up to 5,000 rows. Remove unused rows first."); return }
    const last = reuse ? rows.slice(0, index).findLast(row => row.mode === "serial" && row.manufacturer && row.model) : undefined
    const next = rows.slice()
    next.splice(index, 0, ...Array.from({ length: count }, () => blank(nextMode, last)))
    replace(next)
    setFocus({ index })
  }

  function insert(text: string, at?: { index: number; column: number }) {
    try {
      const result = insertRows(rows, text, at ? rows[at.index].mode : mode, at, reuse)
      replace(result.rows, at ? "paste" : "import")
      if (result.assignedUser) setIgnoredUser(true)
      setFocus({ index: result.start })
      setNotice(`${result.count} ${result.count === 1 ? "row" : "rows"} ${at ? "pasted" : "imported"}.`)
    } catch (reason) { setError((reason as Error).message) }
  }

  async function importFile(input?: File) {
    if (!input || locked.current || sending || unknown) return
    if (!/\.csv$/i.test(input.name)) { setError("Choose a CSV file. For Excel, copy the cells and paste them into the list."); return }
    locked.current = true
    setWorking(true)
    try {
      const bytes = await input.arrayBuffer().catch(() => null)
      if (!bytes) setError("Could not read the file. Save it as UTF-8 CSV and try again.")
      else insert(decodeCsv(bytes))
    } catch (reason) { setError((reason as Error).message) }
    finally { locked.current = false; setWorking(false) }
  }

  async function submit() {
    if (!ready || registrationDrafts.get(draftKey)?.sending) return
    const csv = new File([registrationCsv(rows)], "devices.csv", { type: "text/csv;charset=utf-8" })
    if (csv.size > maxBytes) { setError("The completed CSV exceeds 10 MB. Split the list and try again."); return }
    const body = new FormData()
    body.set("file", csv)
    if (creating) {
      body.set("deviceGroupId", groupName)
      body.set("deviceGroupName", groupName)
    }
    setError(""); setNotice("")
    // Whoever shows this draft when the answer arrives applies it. This editor may be gone by then.
    const settle = registrationDrafts.send(session, draftKey, draft)
    if (!settle) { setError("Sign in again before registering devices."); return }
    try {
      const response = await request(base + "/device-groups" + (creating ? "" : "/" + encodeURIComponent(target) + "/devices/upload"), { method: "POST", body })
      const data: ApiErrorResponse & Partial<AutopilotTrackedWriteResponse> = await response.json().catch(() => null) ?? {}
      if (!data || notConfirmed(response.status, data) || data.error?.code === "PARTNER_CENTER_RESULT_UNKNOWN") throw new Error()
      if (!response.ok) {
        if (response.status === 429) {
          settle({ draft: { ...draft, retryAt: Date.now() + Math.max(1, retrySeconds(response.headers.get("Retry-After"))) * 1000 } })
          return
        }
        const message = response.status === 401 ? "Sign in again before registering devices." :
          response.status === 413 ? "The CSV file is too large. Split the list and try again." :
          data.error?.message || data.message || "Registration refused. Check the device details and try again."
        const next = refusals(rows, data.error?.details, message)
        const index = next.findIndex(row => row.refusal)
        settle({ draft: { ...draft, rows: next, undo: undefined }, row: index < 0 ? undefined : index,
          error: index < 0 ? message : "Check the highlighted rows and correct or remove each device." })
        return
      }
      if (!data.operationId && !["accepted", "success", "completed"].includes(data.status ?? "")) throw new Error()
      settle({ result: { completed: data.status === "completed" || data.status === "success", id: data.operationId ?? "",
        summary: destination + " · " + complete + (complete === 1 ? " device" : " devices") } })
    } catch { settle({ draft: { ...draft, unknown: true } }) }
  }

  async function unlock() {
    setWorking(true)
    const refreshed = await refresh()
    setWorking(false)
    if (refreshed) { setUnknown(false); setError("") }
    else setError("Could not refresh all device groups. Keep the draft locked and check again.")
  }

  if (!open) return null
  const action = !complete ? "Register devices" : (creating ? "Create group and register " : "Register ") + complete + (complete === 1 ? " device" : " devices")
  const confirming = pending !== undefined || clear
  const nextName = groups.find(item => item.deviceGroupId === pending)?.deviceGroupName || "a new device group"
  return <Modal title={result ? result.completed ? "Registration checked" : "Request accepted" : creating ? "Create device group" : "Register devices"}
    description={[customer, "Windows Autopilot"].filter(Boolean).join(" · ")}
    className={styles.dialog + (wide && !result && !confirming ? " " + styles.wide : "")}
    onClose={close} isBusy={busy} dirty={dirty || undefined} dismissible
    headerAction={!result && !confirming && <Button variant="ghost" size="sm" onMouseDown={event => event.preventDefault()} onClick={() => setWide(!wide)}>
            {wide ? <><Minimize2 />Modal</> : <><Expand />Expand</>}
          </Button>}
    footer={result ? <>
      <Button variant="outline" onClick={close}>Done</Button>
      {operations && result.id && <Button onClick={() => { close(); operations(result.id) }}>Open Operations</Button>}
    </> : confirming ? <>
      <Button variant="ghost" onClick={() => { setPending(undefined); setClear(false) }}>Back</Button>
      {clear ? <Button variant="destructive" onClick={() => { replace([blank(mode)], "clear"); setClear(false) }}>Clear rows</Button> : <>
        <Button variant="outline" onClick={() => { reset(); setTarget(pending!); setPending(undefined) }}>Start empty</Button>
        <Button onClick={() => {
          replace(rows.map(row => ({ ...row, refusal: undefined })))
          if (pending !== NEW_GROUP) setName("")
          setTarget(pending!); setPending(undefined)
        }}>Move draft</Button>
      </>}
    </> : <>
      <div className={styles.summary}><strong>{destination}</strong><span>{complete} complete · {fix} to fix</span></div>
      <Button className={styles.closeDraft} variant="ghost" disabled={busy} onClick={close}>Close draft</Button>
      <Button disabled={!ready} onClick={submit}>{sending ? "Sending…" : busy ? "Working…" : action}</Button>
    </>}>
    {result ? <div className={styles.result}><CheckCircle2 size={32} /><h3>{result.completed ? "Check finished" : "Accepted, not yet registered"}</h3>
      <p>{result.summary}</p><p>{operations && result.id ? "Check Operations for each device’s result." : "Check Partner Center for the final registration results."}</p></div>
    : confirming ? <div className={styles.question}>
      <h3>{clear ? "Clear all rows?" : "Keep these devices?"}</h3>
      <p>{clear ? "You can undo this before editing again." : `Move the draft${target && (creating || group) ? " from " + destination : ""} to ${nextName}, or discard the draft and start empty.`}</p>
    </div> : <div className={styles.editor} onDragOver={event => event.preventDefault()} onDrop={event => {
      event.preventDefault()
      if (event.dataTransfer.files.length > 1) setError("Import one CSV file at a time.")
      else void importFile(event.dataTransfer.files[0])
    }}>
      {unknown && <div className="notice-banner notice-banner-warning" role="alert">
        <p>Registration outcome unknown. Check Partner Center and Operations before sending again. This draft is locked to prevent a duplicate request.</p>
        <Button variant="outline" disabled={busy || loading} onClick={unlock}>I checked both · unlock draft</Button>
      </div>}
      <fieldset disabled={busy || unknown} className={styles.controls}>
        <div className={styles.pair}>
          <label>Device group<select className="ui-input" id="add-device-group" value={group || creating ? target : ""} onChange={event => choose(event.target.value)}>
            <option value="" disabled>Choose a group</option>
            {upload && groups.map(item => <option value={item.deviceGroupId} key={item.deviceGroupId}>{item.deviceGroupName}</option>)}
            {create && <option value={NEW_GROUP}>New device group…</option>}
          </select></label>
          <label>Identify new rows by<select className="ui-input" value={mode} onChange={event => {
            const next = event.target.value as Mode
            const last = rows.at(-1)
            if (last && !last.edited) {
              const previous = reuse ? rows.findLast(row => row.mode === "serial" && row.manufacturer && row.model) : undefined
              setRows([...rows.slice(0, -1), blank(next, previous)]); setFocus({ index: rows.length - 1 })
            }
            else add(1, next)
            setMode(next)
          }}>{Object.entries(modes).map(([key, title]) => <option key={key} value={key}>{title}</option>)}</select></label>
        </div>
        {!enabled && !unknown && <p className="field-error-text">{loading ? "Loading device groups..." :
          !groups.length && !create ? "No device group is available. Ask a partner administrator for help." :
          "Refresh the device list before registering devices."}</p>}
        {target && !creating && !group && <p className="field-error-text">This device group is no longer available. Choose another group.</p>}
        {creating && <div className={styles.pair}>
          <label>New group name<input className="ui-input" autoComplete="off" value={name} onChange={event => { setName(event.target.value); setError("") }} aria-invalid={Boolean(duplicate)} /></label>
          <p>{duplicate ? <span className="field-error-text" role="alert">This device group already exists. Choose it above or enter another name.</span> : "The group is created with its first devices. You cannot rename it later."}</p>
        </div>}
        <div className={styles.tools}>
          <h3>Devices</h3>
          <Button size="sm" variant="outline" onClick={() => file.current?.click()}><Upload />Import file</Button>
          <input hidden ref={file} type="file" accept=".csv,text/csv" onChange={event => { void importFile(event.target.files?.[0]); event.target.value = "" }} />
          <div className={styles.templates} onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) setTemplates(false) }}>
            <Button size="sm" variant="outline" aria-expanded={templates} onClick={() => setTemplates(!templates)}>Templates<ChevronDown /></Button>
            {templates && <div><a download href="/api/v1/devices/autopilot/template">CSV template</a><a download href="/autopilot.xlsx">Excel template</a></div>}
          </div>

        </div>
        <div className={styles.hint}><span><ScanLine size={16} />Type, scan, paste from Excel or drop a CSV</span>
          {mode === "serial" && <label><input type="checkbox" checked={reuse} onChange={event => setReuse(event.target.checked)} />Reuse manufacturer and model</label>}
        </div>
        {ignoredUser && <p role="status">Assigned User was ignored. This registration does not assign users.</p>}
        {retryAt > 0 && <p role="alert" className="field-error-text">Too many requests. Try again after {formatDateTime(retryAt)} (Vienna time).</p>}
        {error && <p role="alert" className="field-error-text">{error}</p>}
        {!rows.length && <p>Add a row or import a CSV to start the list.</p>}
        <RegistrationGrid rows={rows} checks={checks} focus={focus}
          change={(index, field, value) => {
            const next = rows.slice()
            next[index] = editRow(rows[index], { [field]: value })
            // Typing goes on after the first character cleared the other identifiers, so their Undo has to stay.
            if (undo?.label === "edit" && rows.every((row, i) => i === index || row === undo.rows[i])) setRows(next)
            else replace(next, next[index].cleared && !rows[index].cleared ? "edit" : "")
          }}
          remove={index => replace(rows.filter((_, i) => i !== index), "removal")}
          advance={index => {
            if (rows[index + 1]?.mode === rows[index].mode) setFocus({ index: index + 1 })
            else add(1, rows[index].mode, index + 1)
          }}
          paste={(text, index, column) => insert(text, { index, column })} />
        <div className={styles.tools}>
          <Button variant="outline" size="sm" onClick={() => add(1)}><Plus />Add row</Button>
          <Button variant="ghost" size="sm" onClick={() => add(10)}>+ 10 rows</Button>
          {undo && <Button variant="ghost" size="sm" onClick={() => { replace(undo.rows); setNotice("Change undone.") }}><Undo2 />Undo {undo.label}</Button>}
          <Button variant="ghost" size="sm" disabled={!rows.length} onClick={() => setClear(true)}>Clear list</Button>
        </div>
        <span role="status" className="sr-only">{notice}</span>
        <p className="field-helper-text">Use exact OEM values. Complete means filled in only. Up to 5,000 rows and 10 MB per CSV.</p>
      </fieldset>
    </div>}
  </Modal>
}
