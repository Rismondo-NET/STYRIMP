import { useCallback, useEffect, useImperativeHandle, useLayoutEffect, useMemo, useRef, useState, type Ref } from "react"
import { CheckCircle2, ChevronDown, Expand, Minimize2, Plus, ScanLine, Undo2, Upload } from "lucide-react"
import Modal from "@/components/ui/modal"
import { Button } from "@/components/ui/button"
import { useLeaveGuard } from "@/components/ui/useLeaveGuard"
import { requestLeave } from "@/lib/leave"
import { useBusy } from "@/lib/busy"
import { formatDateTime } from "@/lib/datetime"
import { notConfirmed, retrySeconds } from "@/lib/autopilot-operations"
import { blank, decodeCsv, editRow, hasDeviceDetails, insertRows, maxBytes, maxRows, refusals, registrationCsv, validate, type Field, type Mode, type Row } from "@/lib/registration"
import type { ApiErrorResponse, AutopilotDeviceGroup, AutopilotTrackedWriteResponse } from "@/types/autopilot"
import { RegistrationGrid } from "./RegistrationGrid"
import styles from "./registration.module.css"

export const NEW_GROUP = "//new"
export type Launcher = { open: (id?: string) => void }
type Props = {
  ref: Ref<Launcher>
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

export function Registration({ ref, ...props }: Props) {
  const [target, setTarget] = useState<string>()
  const close = useCallback(() => setTarget(undefined), [])
  useImperativeHandle(ref, () => ({
    open(id) {
      setTarget(current => current ?? id ?? (props.upload && props.groups.length === 1 ? props.groups[0].deviceGroupId : ""))
    },
  }))
  return target === undefined ? null : <Editor {...props} initialTarget={target} close={close} />
}

// Unmounting the editor releases the rows, file input, undo history and any pending confirmation.
function Editor({ initialTarget, close, groups, customer, create, upload, enabled, loading, request, base, refresh, uncertain, operations }:
    Omit<Props, "ref"> & { initialTarget: string; close: () => void }) {
  const [wide, setWide] = useState(false)
  const [target, setTarget] = useState(initialTarget)
  const [name, setName] = useState("")
  const [pending, setPending] = useState<string>()
  const [clear, setClear] = useState(false)
  const [mode, setMode] = useState<Mode>("serial")
  const [reuse, setReuse] = useState(true)
  const [rows, setRows] = useState<Row[]>(initial)
  const [undo, setUndo] = useState<{ rows: Row[]; label: string }>()
  const [focus, setFocus] = useState<{ index: number; field?: Field } | null>(null)
  const [error, setError] = useState("")
  const [retryAt, setRetryAt] = useState(0)
  const [ignoredUser, setIgnoredUser] = useState(false)
  const [notice, setNotice] = useState("")
  const [unknown, setUnknown] = useState(false)
  const [busy, setBusy] = useState(false)
  const [reading, setReading] = useState(false)
  const mounted = useRef(false)
  useLayoutEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])
  const [result, setResult] = useState<{ id: string; summary: string; completed: boolean }>()
  const [templates, setTemplates] = useState(false)
  const file = useRef<HTMLInputElement>(null)
  const locked = useRef(false)
  useBusy(busy)

  const checks = useMemo(() => validate(rows), [rows])
  const complete = checks.filter(check => check?.message === "").length
  const fix = checks.filter(check => check?.message).length
  const dirty = reading || unknown || hasDeviceDetails(rows, name)
  const { dialog, rememberField, keep, discard } = useLeaveGuard(dirty, busy, close)
  const leave = () => requestLeave(close)
  const creating = target === NEW_GROUP
  const groupName = name.trim()
  const duplicate = creating && groupName && groups.some(group =>
    [group.deviceGroupId, group.deviceGroupName].some(value => value.trim().toLowerCase() === groupName.toLowerCase()))
  const group = groups.find(item => item.deviceGroupId === target)
  const destination = creating ? groupName || "New device group" : group?.deviceGroupName || "Choose a group"
  const valid = creating ? create && Boolean(groupName) && !duplicate : upload && Boolean(group)
  const ready = !retryAt && enabled && valid && complete > 0 && !fix && !busy && !reading && !unknown

  useEffect(() => {
    if (!retryAt) return
    const timer = window.setTimeout(() => setRetryAt(0), Math.max(0, retryAt - Date.now()))
    return () => window.clearTimeout(timer)
  }, [retryAt])

  function reset() {
    setRows(initial()); setUndo(undefined); setName(""); setMode("serial"); setTarget(""); setReuse(true); setWide(false)
    setNotice(""); setError(""); setFocus(null); setIgnoredUser(false)
  }

  function choose(id: string) {
    if (id === target) return
    if (dirty || undo) setPending(id)
    else { setTarget(id); setError("") }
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
    if (!input || locked.current || unknown) return
    if (!/\.csv$/i.test(input.name)) { setError("Choose a CSV file. For Excel, copy the cells and paste them into the list."); return }
    locked.current = true
    setReading(true)
    try {
      const bytes = await input.arrayBuffer().catch(() => null)
      if (!mounted.current) return
      if (!bytes) setError("Could not read the file. Save it as UTF-8 CSV and try again.")
      else insert(decodeCsv(bytes))
    } catch (reason) { setError((reason as Error).message) }
    finally { locked.current = false; setReading(false) }
  }

  async function submit() {
    if (!ready || locked.current) return
    const csv = new File([registrationCsv(rows)], "devices.csv", { type: "text/csv;charset=utf-8" })
    if (csv.size > maxBytes) { setError("The completed CSV exceeds 10 MB. Split the list and try again."); return }
    const body = new FormData()
    body.set("file", csv)
    if (creating) {
      body.set("deviceGroupId", groupName)
      body.set("deviceGroupName", groupName)
    }
    locked.current = true
    setBusy(true); setError(""); setNotice("")
    try {
      const response = await request(base + "/device-groups" + (creating ? "" : "/" + encodeURIComponent(target) + "/devices/upload"), { method: "POST", body })
      const data: ApiErrorResponse & Partial<AutopilotTrackedWriteResponse> = await response.json().catch(() => null) ?? {}
      if (!mounted.current) return
      if (!data || notConfirmed(response.status, data) || data.error?.code === "PARTNER_CENTER_RESULT_UNKNOWN") throw new Error()
      if (!response.ok) {
        if (response.status === 429) {
          setRetryAt(Date.now() + Math.max(1, retrySeconds(response.headers.get("Retry-After"))) * 1000)
          return
        }
        const message = response.status === 401 ? "Sign in again before registering devices." :
          response.status === 413 ? "The CSV file is too large. Split the list and try again." :
          data.error?.message || data.message || "Registration refused. Check the device details and try again."
        const next = refusals(rows, data.error?.details, message)
        const index = next.findIndex(row => row.refusal)
        setRows(next); setUndo(undefined)
        setError(index < 0 ? message : "Check the highlighted rows and correct or remove each device.")
        if (index >= 0) setFocus({ index })
        return
      }
      if (!data.operationId && !["accepted", "success", "completed"].includes(data.status ?? "")) throw new Error()
      setResult({ completed: data.status === "completed" || data.status === "success", id: data.operationId ?? "", summary: destination + " · " + complete + (complete === 1 ? " device" : " devices") })
      reset(); refresh()
    } catch { if (mounted.current) { setUnknown(true); uncertain() } }
    finally { locked.current = false; setBusy(false) }
  }

  async function unlock() {
    setBusy(true)
    const refreshed = await refresh()
    setBusy(false)
    if (refreshed) { setUnknown(false); setError("") }
    else setError("Could not refresh all device groups. Keep the form locked and check again.")
  }

  const action = !complete ? "Register devices" : (creating ? "Create group and register " : "Register ") + complete + (complete === 1 ? " device" : " devices")
  const confirming = pending !== undefined || clear
  const nextName = groups.find(item => item.deviceGroupId === pending)?.deviceGroupName || "a new device group"
  return <>
    <dialog ref={dialog} className={styles.discard} role="alertdialog" aria-labelledby="discard-device-title"
      aria-describedby="discard-device-description" onCancel={event => { event.preventDefault(); keep() }}>
      <h3 id="discard-device-title">Discard the device details?</h3>
      <p id="discard-device-description">{unknown ? "The registration result is unknown. Check Operations and Partner Center before registering again." : "You will lose the details you entered or imported."}</p>
      <div>
        <Button autoFocus variant="outline" onClick={keep}>Keep editing</Button>
        <Button variant="destructive" onClick={discard}>Discard details</Button>
      </div>
    </dialog>
  <Modal title={result ? result.completed ? "Registration checked" : "Request accepted" : creating ? "Create device group" : "Register devices"}
    description={[customer, "Windows Autopilot"].filter(Boolean).join(" · ")}
    className={styles.dialog + (wide && !result && !confirming ? " " + styles.wide : "")}
    onClose={leave} isBusy={busy} dirty={false} dismissible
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
        }}>Keep details</Button>
      </>}
    </> : <>
      <div className={styles.summary}><strong>{destination}</strong><span>{complete} complete · {fix} to fix</span></div>
      <Button className={styles.closeEditor} variant="ghost" disabled={busy} onClick={leave}>Close registration</Button>
      <Button disabled={!ready} onClick={submit}>{busy ? "Working…" : reading ? "Reading file…" : action}</Button>
    </>}>
    {result ? <div className={styles.result}><CheckCircle2 size={32} /><h3>{result.completed ? "Check finished" : "Accepted, not yet registered"}</h3>
      <p>{result.summary}</p><p>{operations && result.id ? "Check Operations for each device’s result." : "Check Partner Center for the final registration results."}</p></div>
    : confirming ? <div className={styles.question}>
      <h3>{clear ? "Clear all rows?" : "Keep these devices?"}</h3>
      <p>{clear ? "You can undo this before editing again." : `Use these device details for ${nextName}, or start with an empty list.`}</p>
    </div> : <div className={styles.editor} data-allow-commands onFocusCapture={event => rememberField(event.target)}
      onDragOver={event => event.preventDefault()} onDrop={event => {
      event.preventDefault()
      if (event.dataTransfer.files.length > 1) setError("Import one CSV file at a time.")
      else void importFile(event.dataTransfer.files[0])
    }}>
      {unknown && <div className="notice-banner notice-banner-warning" role="alert">
        <p>Registration outcome unknown. Check Partner Center and Operations before sending again. This form is locked to prevent a duplicate request.</p>
        <Button variant="outline" disabled={busy || loading} onClick={unlock}>I checked both · unlock form</Button>
      </div>}
      {busy && !unknown && <p role="status">Sending registration. Stay on this page until it finishes. If interrupted, check Operations before trying again.</p>}
      <fieldset disabled={busy || reading || unknown} className={styles.controls}>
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
  </>
}
