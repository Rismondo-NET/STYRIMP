import { useEffect, useState } from "react"
import { ArrowLeftRight, CheckCircle2, Clock3, RefreshCw, TriangleAlert, Upload } from "lucide-react"
import { CopyValue, InventoryTable, type Column } from "@/components/inventory/InventoryTable"
import { Button } from "@/components/ui/button"
import { formatDate, formatTime } from "@/lib/datetime"
import { operationLabel, resultLabel, resultCounts, type DeviceOperation, type DeviceProgress } from "@/lib/autopilot-operations"
import { keepInAddress } from "@/lib/address"
import styles from "./operations.module.css"

type Row = DeviceOperation & { id: string }
const unavailable = "This operation is not available for this customer."
type Source = { groups: Map<string, string>; basePath: string; request: typeof fetch }
const categories = { all: "All", importing: "In progress", attention: "Needs attention", completed: "Completed" }
const action = (row: DeviceOperation) => row.kind === "move" ? "Move" : "Register"
const title = (row: DeviceOperation) => action(row) + " " + row.total + (row.total === 1 ? " device" : " devices")
const category = (row: DeviceOperation) => row.status === "submitted" || row.status === "failed" ? "attention" : row.status
const checked = (row: DeviceOperation) => row.succeeded + row.failed
const result = (row: DeviceOperation) => row.status === "submitted" ? "Awaiting result" : categories[category(row)]

function Progress({ row }: { row: DeviceOperation }) {
  if (!row.total || (row.status === "submitted" && !checked(row))) return <small>Awaiting result</small>
  if (row.status === "failed") return <span>{checked(row)} / {row.total}</span>
  return <div className={styles.progress}>
    {checked(row)} / {row.total}
    <progress aria-label="Devices checked" value={checked(row)} max={row.total} />
  </div>
}

function Result({ row }: { row: DeviceOperation }) {
  const Icon = row.status === "completed" ? CheckCircle2 : row.status === "importing" ? Clock3 : TriangleAlert
  return <span className={styles.result} data-result={category(row)}><Icon size={16} />{result(row)}</span>
}

const columns: Column<Row>[] = [
  { key: "operation", label: "Operation", width: 250, min: 165, max: 480, text: title },
  { key: "progress", label: "Checked", width: 180, min: 115, max: 300, text: row => checked(row) + " / " + row.total,
    sort: checked, cell: row => <Progress row={row} /> },
  { key: "result", label: "Result", width: 205, min: 150, max: 350, text: result, cell: row => <Result row={row} /> },
  { key: "started", label: "Started", width: 145, min: 115, max: 250, text: row => formatDate(row.createdAt),
    sort: row => Date.parse(row.createdAt), cell: row => <div>{formatTime(row.createdAt)}<br /><small>{formatDate(row.createdAt)}</small></div> },
  { key: "total", label: "Devices", width: 100, min: 85, max: 180, text: row => String(row.total), sort: row => row.total },
  { key: "kind", label: "Action", width: 120, min: 100, max: 180, text: action },
  { key: "id", label: "Operation ID", width: 220, min: 150, max: 420, text: row => row.id },
]

async function read<T>({ basePath, request }: Omit<Source, "groups">, signal: AbortSignal, id?: string): Promise<T> {
  const path = id ? "/" + encodeURIComponent(id) : ""
  const response = await request(basePath + "/operations" + path, { cache: "no-store", signal })
  if (id && response.status === 404) throw new Error(unavailable)
  if (!response.ok) throw new Error()
  return response.json()
}

function OperationDetail({ groups, basePath, request, id, refresh }: Source & { id: string; refresh: number }) {
  const [detail, setDetail] = useState<DeviceProgress>()
  const [attentionOnly, setAttentionOnly] = useState(false)
  const [error, setError] = useState("")
  useEffect(() => {
    keepInAddress({ tab: "operations", operationId: id })
    return () => {
      if (new URL(location.href).searchParams.get("operationId") === id) keepInAddress({ operationId: "" })
    }
  }, [id])
  useEffect(() => {
    const controller = new AbortController()
    let timer: number | undefined
    async function load() {
      try {
        const payload = await read<DeviceProgress>({ basePath, request }, controller.signal, id)
        if (controller.signal.aborted) return
        setDetail(payload)
        setError("")
        if (payload.operation.status === "importing") timer = window.setTimeout(load, 10000)
      } catch (reason) {
        if (!controller.signal.aborted) setError(reason instanceof Error && reason.message === unavailable ? unavailable : "Could not load the latest device results. Refresh results to try again.")
      }
    }
    void load()
    return () => { controller.abort(); window.clearTimeout(timer) }
  }, [basePath, request, id, refresh])

  const issue = error && <p role="alert" className="field-error-text">{error}</p>
  if (!detail || error === unavailable) return issue || <p role="status">Loading device results...</p>
  const { operation, results } = detail
  const { failed, unconfirmed, restored, skipped } = resultCounts(results)
  const stopped = unconfirmed > 0 && operation.status !== "importing"
  return <>
    {issue}
    <div><span>Result</span><Result row={operation} /></div>
    <div><span>Operation ID</span>{id}<CopyValue label="operation ID" value={id} /></div>
    <div><span>Started</span>{formatDate(operation.createdAt)} · {formatTime(operation.createdAt)}</div>
    <section className={styles.details}>
      <h3>{stopped ? "Check stopped · results unconfirmed" : checked(operation) === operation.total ? "Check finished" : "Check progress"}</h3>
      {!stopped && <Progress row={operation} />}
      <p role="status">{operation.succeeded} {operation.kind === "move" ? "moved" : "registered"} · {failed} failed · {unconfirmed} unconfirmed{restored > 0 && " · " + restored + " restored"}{skipped > 0 && " · " + skipped + " skipped"}</p>
      {operation.status === "importing" && <p>You can close this page and return to Operations.</p>}
      {(unconfirmed > 0 || operation.status === "submitted") && <p className="notice-banner notice-banner-warning" role="alert">
        {unconfirmed ? "Some device results are unconfirmed." : "Automatic checks are unavailable."} Check Partner Center and refresh the device list before making changes.
      </p>}
      <h3>Device results</h3>
      {!!(failed || unconfirmed) && <label><input type="checkbox" checked={attentionOnly} onChange={event => setAttentionOnly(event.target.checked)} /> Needs attention only</label>}
      {results.map(row => {
        if (attentionOnly && row.status !== "failed" && row.status !== "restore_failed" && resultLabel(row.status) !== "Unconfirmed") return null
        const serial = row.serialNumber || row.deviceId
        return <div className={styles.device} key={row.row}>
          <div><strong>{serial || "Serial unavailable"}</strong>{serial && <CopyValue label={"device " + row.row} value={serial} />}
            <span>{resultLabel(row.status)}</span></div>
          <small>Row {row.row} · {row.sourceDeviceGroupId && (groups.get(row.sourceDeviceGroupId) || row.sourceDeviceGroupId) + " → "}{groups.get(row.targetDeviceGroupId) || row.targetDeviceGroupId}</small>
          {row.notProven && <p>Registration not proven</p>}
          {row.message && <p>{row.message}</p>}
        </div>
      })}
    </section>
  </>
}

export function AutopilotOperations({ groups, basePath, request, initialId, userId, viewDevices, refresh, reload }: Source & {
  initialId: string; userId: string; viewDevices: () => void; refresh: number; reload: () => void
}) {
  const [items, setItems] = useState<Row[]>()
  const [error, setError] = useState("")
  const [search, setSearch] = useState("")
  const [kind, setKind] = useState("")
  const [view, setView] = useState("all")
  const clear = () => { setSearch(""); setKind(""); setView("all") }
  useEffect(() => {
    const controller = new AbortController()
    const { signal } = controller
    let timer: number | undefined
    async function load() {
      try {
        const list = await read<{ items: DeviceOperation[] }>({ basePath, request }, signal)
        if (signal.aborted) return
        const operations = [...list.items]
        // A deep link can point outside the twenty recent operations.
        let missing = ""
        if (initialId && !operations.some(row => row.operationId === initialId)) {
          try {
            const detail = await read<DeviceProgress>({ basePath, request }, signal, initialId)
            if (detail.operation.operationId === initialId) operations.unshift(detail.operation)
            else missing = unavailable
          } catch (reason) {
            missing = reason instanceof Error && reason.message === unavailable ? unavailable : "Could not load this operation. Refresh results to try again."
          }
        }
        if (signal.aborted) return
        setItems(operations.map(row => ({ ...row, id: row.operationId })))
        setError(missing)
        if (operations.some(row => row.status === "importing")) timer = window.setTimeout(load, 10000)
      } catch { if (!signal.aborted) setError("Could not load the latest results. Refresh results to try again.") }
    }
    void load()
    return () => { controller.abort(); window.clearTimeout(timer) }
  }, [basePath, request, initialId, refresh])

  const matching = (items ?? []).filter(row => (!kind || row.kind === kind) &&
    [row.id, row.kind, title(row), result(row), formatDate(row.createdAt)].join(" ").toLowerCase().includes(search.trim().toLowerCase()))
  const rows = matching.filter(row => view === "all" || category(row) === view)
  const counts = Object.fromEntries(Object.keys(categories).map(key => [key, matching.filter(row => key === "all" || category(row) === key).length]))
  return <div id="autopilot-panel-operations" className="autopilot-table-region" role="tabpanel" aria-labelledby="autopilot-tab-operations">
    {error && <p role="alert" className="field-error-text">{error}</p>}
    {items ? <InventoryTable noun="operations" label="Device operations" storageKey={"styrimp:inventory:operations:" + userId}
      columns={columns} rows={rows} detailRows={items} opened={initialId} selectable={false}
      defaults={{ keys: ["operation", "progress", "result", "started"], height: 56, widths: {} }}
      category={{ label: "Result", options: categories, initial: "all", value: view, change: setView, counts }}
      filters={[{ label: "Action", options: { "": "All actions", upload: "Register", move: "Move" }, value: kind, change: setKind }]}
      search={search} placeholder="Search operations" onSearch={setSearch} clear={clear}
      identity={row => ({ icon: row.kind === "move" ? <ArrowLeftRight size={20} /> : <Upload size={20} />, secondary: operationLabel(row) })}
      details={row => <OperationDetail groups={groups} key={row.id} basePath={basePath} request={request} id={row.id} refresh={refresh} />}
      actions={() => <>
        <Button variant="outline" onClick={reload}><RefreshCw size={16} />Refresh results</Button>
        <Button onClick={viewDevices}>View devices</Button>
      </>}
      empty={<div className="empty-panel">{items.length ? <>No matching operations. <Button variant="outline" onClick={clear}>Clear filters</Button></> :
        "No recent operations. Register or move devices to see results here."}</div>} /> :
      !error && <p role="status">Loading operations...</p>}
  </div>
}
