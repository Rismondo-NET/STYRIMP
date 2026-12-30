"use client"

import { useEffect, useRef, useState } from "react"
import Modal from "@/components/ui/modal"
import { Button } from "@/components/ui/button"
import { moveRequest, operationLabel, resultLabel, type DeviceOperation, type DeviceProgress } from "@/lib/autopilot-operations"
import { formatDateTime } from "@/lib/datetime"
import type { AutopilotDevice, AutopilotDeviceGroup } from "@/types/autopilot"

type OperationProps = {
  basePath: string
  request: typeof fetch
}

export function MoveDevicesDialog({ basePath, request, devices, groups, onClose, onStarted }: OperationProps & {
  devices: AutopilotDevice[]
  groups: AutopilotDeviceGroup[]
  onClose: () => void
  onStarted: (id: string) => void
}) {
  const targets = groups.filter((group) => !devices.some((device) => device.deviceGroupId === group.deviceGroupId))
  const [create, setCreate] = useState(!targets.length)
  const [target, setTarget] = useState("")
  const [review, setReview] = useState<string[] | null>(null)
  const [confirmed, setConfirmed] = useState(false)
  const [busy, setBusy] = useState(false)
  const confirmation = useRef<HTMLParagraphElement>(null)
  useEffect(() => { if (review) confirmation.current?.focus() }, [review])
  const [error, setError] = useState("")
  const duplicate = create && groups.some((group) => group.deviceGroupId.toLowerCase() === target.trim().toLowerCase())
  const targetName = targets.find((group) => group.deviceGroupId === target)?.deviceGroupName || target
  const unproven = devices.filter((device) => review?.includes(device.id))
  const disabledReason = !target.trim() ? "Choose a Device Group or enter a new name." :
    duplicate ? "This Device Group already exists. Choose a different name." :
    unproven.length && !confirmed ? "Confirm the registration risk to continue." : ""

  async function submit() {
    if (busy || disabledReason) return
    setBusy(true)
    setError("")
    const fallback = review ? "The move request could not be confirmed. Refresh the device list and check Operations before trying again." :
      "Could not check the devices. Refresh devices and try again."
    try {
      const response = await request(basePath + (review ? "/moves" : "/moves/preflight"), {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(moveRequest(devices, target, create, Boolean(review && unproven.length && confirmed))),
      })
      const data = await response.json()
      if (!response.ok) {
        setError(data?.error?.message || data?.message || fallback)
        setConfirmed(false)
        setReview(null)
      } else if (!review && Array.isArray(data.notProvenDeviceIds)) {
        setReview(data.notProvenDeviceIds)
      } else if (review && response.status === 202 && data.operationId) {
        onStarted(data.operationId)
      } else {
        setError(fallback)
      }
    } catch {
      setError(fallback)
    } finally {
      setBusy(false)
    }
  }

  return <Modal title={review ? "Confirm device move" : "Move selected devices"} className="autopilot-modal-card" dismissible={!review}
    description={`${devices.length} selected · ${[...new Set(devices.map((d) => d.deviceGroupName))].join(", ")}`}
    isBusy={busy} onClose={onClose} footer={<>
      <span className="field-helper-text" id="move-reason" aria-live="polite">{disabledReason}</span>
      <Button variant="ghost" disabled={busy} onClick={onClose}>Cancel</Button>
      <Button variant={review ? "destructive" : "default"} disabled={busy || Boolean(disabledReason)}
        aria-describedby="move-reason" onClick={() => void submit()}>
        {busy ? review ? "Starting move..." : "Checking devices..." : review ? "Move devices" : "Review move"}
      </Button>
    </>}>
    <div className="modal-form">
      {review ? <>
        <p ref={confirmation} tabIndex={-1}>Microsoft will remove each device and register it again in {create ? "the new Device Group " : ""}<strong>{targetName}</strong>.
          The group tag and assigned user set in the customer’s Intune can be lost. Removing the last device can also remove its Device Group.</p>
        {unproven.length ? <>
          <p className="notice-banner notice-banner-warning" role="alert">
            Registration is not proven for {unproven.length} of {devices.length} devices. Only the serial number, manufacturer and model are available.
            Microsoft may refuse to register these devices again, even in the original Device Group.
          </p>
          <p className="detail-mono">{unproven.map((device) => device.serialNumber || device.id).join(", ")}</p>
          <label><input type="checkbox" checked={confirmed} disabled={busy} onChange={(event) => setConfirmed(event.target.checked)} /> I understand these devices could be left unregistered.</label>
        </> : <p>A hardware hash or Windows product ID is available for every selected device. Registration can still fail.</p>}
        <Button variant="outline" disabled={busy} onClick={() => { setReview(null); setConfirmed(false) }}>Change target</Button>
      </> : <>
        {targets.length ? <label>
          <input type="checkbox" disabled={busy} checked={create} onChange={(event) => { setCreate(event.target.checked); setTarget("") }} /> Create a new Device Group
        </label> : null}
        <label>
          <span className="field-label">{create ? "New Device Group name" : "Target Device Group"}</span>
          {create ? <input className="ui-input" value={target} onChange={(event) => setTarget(event.target.value)} disabled={busy} /> :
            <select className="ui-input" value={target} onChange={(event) => setTarget(event.target.value)} disabled={busy}>
              <option value="">Select a Device Group</option>
              {targets.map((group) => <option key={group.deviceGroupId} value={group.deviceGroupId}>{group.deviceGroupName}</option>)}
            </select>}
        </label>
      </>}
      {error ? <p className="field-error-text" role="alert">{error}</p> : null}
    </div>
  </Modal>
}

export function AutopilotOperations({ basePath, request, initialId }: OperationProps & { initialId: string }) {
  const [items, setItems] = useState<DeviceOperation[] | null>(null)
  const [selected, setSelected] = useState(initialId)
  const [detail, setDetail] = useState<DeviceProgress | null>(null)
  const [error, setError] = useState(false)
  const [refresh, setRefresh] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    const { signal } = controller
    let timer: number | undefined
    async function read<T>(path: string): Promise<T> {
      const response = await request(basePath + "/operations" + path, { cache: "no-store", signal })
      if (!response.ok) throw new Error()
      return response.json()
    }
    async function load() {
      try {
        const list = await read<{ items: DeviceOperation[] }>("")
        if (signal.aborted) return
        setItems(list.items)
        const id = selected || list.items[0]?.operationId
        const progress = id ? await read<DeviceProgress>("/" + encodeURIComponent(id)) : null
        if (signal.aborted) return
        setDetail(progress)
        setError(false)
        if (progress?.operation.status === "importing" || list.items.some((item) => item.status === "importing"))
          timer = window.setTimeout(load, 10000)
      } catch {
        if (!signal.aborted) setError(true)
      }
    }
    void load()
    return () => { controller.abort(); window.clearTimeout(timer) }
  }, [basePath, request, selected, refresh])

  const current = detail?.operation
  return <div id="autopilot-panel-operations" className="autopilot-table-region" role="tabpanel" aria-labelledby="autopilot-tab-operations">
    {items || error ? <div className="autopilot-operations-bar">
      {items?.length || current ? <label><span className="field-label">Recent operations</span>
        <select className="ui-input" value={selected || current?.operationId || ""}
          onChange={(event) => { setSelected(event.target.value); setDetail(null) }}>
          {selected && current && !items?.some((item) => item.operationId === selected) ?
            <option value={selected}>{formatDateTime(current.createdAt)} · {operationLabel(current)}</option> : null}
          {items?.map((operation) => <option key={operation.operationId} value={operation.operationId}>
            {formatDateTime(operation.createdAt)} · {operationLabel(operation)}
          </option>)}
        </select>
      </label> : null}
      <Button variant="outline" onClick={() => setRefresh((n) => n + 1)}>Refresh results</Button>
    </div> : null}
    {error ? <p role="alert" className="field-error-text">Could not load the latest results. Refresh results to try again.</p> : null}
    {current && detail ? <>
      <p role="status">{operationLabel(current)}{current.status === "importing" ? ". You can close this page and return to Operations." :
        current.status === "submitted" ? ". Automatic checks are unavailable. Check Partner Center and refresh the device list before trying again." : ""}</p>
      {detail.results.some(row => resultLabel(row.status) === "Unconfirmed") &&
        <p role="alert">Some results are unknown. Refresh the device list and check Partner Center before trying again.</p>}
      <div className="table-wrap autopilot-table-wrap"><table className="ui-table">
        <thead><tr><th>Row</th><th>Device</th><th>Target Device Group</th><th>Result</th></tr></thead>
        <tbody>{detail.results.map((row) => <tr key={row.row}>
          <td>{row.row}</td>
          <td><span className="autopilot-serial">{row.serialNumber || row.deviceId || "Serial unavailable"}</span>
            {row.sourceDeviceGroupId ? <div className="table-secondary-text">From {row.sourceDeviceGroupId}</div> : null}
            {row.notProven ? <div className="table-secondary-text">Registration not proven</div> : null}</td>
          <td>{row.targetDeviceGroupId}</td>
          <td>{resultLabel(row.status)}{row.message ? <div className="table-secondary-text">{row.message}</div> : null}</td>
        </tr>)}</tbody>
      </table></div>
    </> : !error ? <p className="empty-panel" role="status">{items?.length === 0 ? "No recent operations. Upload or move devices to see results here." : "Loading device results..."}</p> : null}
  </div>
}
