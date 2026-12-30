"use client"

import { useEffect, useRef, useState } from "react"
import Modal from "@/components/ui/modal"
import { Button } from "@/components/ui/button"
import { moveRequest, notConfirmed } from "@/lib/autopilot-operations"
export { AutopilotOperations } from "./devices/OperationsInventory"
import type { AutopilotDevice, AutopilotDeviceGroup } from "@/types/autopilot"

type OperationProps = {
  basePath: string
  request: typeof fetch
}

export function MoveDevicesDialog({ basePath, request, devices, groups, onClose, onStarted }: OperationProps & {
  devices: AutopilotDevice[]
  groups: AutopilotDeviceGroup[]
  onClose: (uncertain: boolean) => void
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
  const duplicate = create && groups.some((group) => [group.deviceGroupId, group.deviceGroupName].some(value => value.trim().toLowerCase() === target.trim().toLowerCase()))
  const targetName = targets.find((group) => group.deviceGroupId === target)?.deviceGroupName || target
  const unproven = devices.filter((device) => review?.includes(device.id))
  const [uncertain, setUncertain] = useState(false)
  const disabledReason = uncertain ? "Move outcome unknown. Check Operations and Partner Center before trying again." :
    !target.trim() ? "Choose a device group or enter a new name." :
    duplicate ? "This device group already exists. Choose a different name." :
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
      const data = await response.json().catch(() => null)
      if (review && (notConfirmed(response.status, data) || data?.error?.code === "PARTNER_CENTER_RESULT_UNKNOWN")) {
        setUncertain(true)
      } else if (!response.ok) {
        setError(data?.error?.message || data?.message || fallback)
        setConfirmed(false)
        setReview(null)
      } else if (!review && Array.isArray(data?.notProvenDeviceIds)) {
        setReview(data.notProvenDeviceIds)
      } else if (review && response.status === 202 && typeof data?.operationId === "string" && data.operationId.trim()) {
        onStarted(data.operationId)
      } else if (review) {
        setUncertain(true)
      } else {
        setError(fallback)
      }
    } catch {
      if (review) setUncertain(true)
      else setError(fallback)
    } finally {
      setBusy(false)
    }
  }

  return <Modal title={review ? "Confirm device move" : "Move selected devices"} className="autopilot-modal-card" dismissible={!review}
    description={`${devices.length} selected · ${[...new Set(devices.map((d) => d.deviceGroupName))].join(", ")}`}
    isBusy={busy} onClose={() => onClose(uncertain)} footer={<>
      <span className="field-helper-text" id="move-reason" aria-live="polite">{disabledReason}</span>
      <Button variant="ghost" disabled={busy} onClick={() => onClose(uncertain)}>Cancel</Button>
      <Button variant={review ? "destructive" : "default"} disabled={busy || Boolean(disabledReason)}
        aria-describedby="move-reason" onClick={() => void submit()}>
        {busy ? review ? "Starting move..." : "Checking devices..." : review ? "Move devices" : "Review move"}
      </Button>
    </>}>
    <div className="modal-form">
      {review ? <>
        <p ref={confirmation} tabIndex={-1}>Microsoft will remove each device and register it again in {create ? "the new device group " : ""}<strong>{targetName}</strong>.
          The group tag and assigned user set in the customer’s Intune can be lost. Removing the last device can also remove its device group.</p>
        {unproven.length ? <>
          <p className="notice-banner notice-banner-warning" role="alert">
            Registration is not proven for {unproven.length} of {devices.length} devices. Only the serial number, manufacturer and model are available.
            Microsoft may refuse to register these devices again, even in the original device group.
          </p>
          <p className="detail-mono">{unproven.map((device) => device.serialNumber || device.id).join(", ")}</p>
          <label><input type="checkbox" checked={confirmed} disabled={busy || uncertain} onChange={(event) => setConfirmed(event.target.checked)} /> I understand these devices could be left unregistered.</label>
        </> : <p>A hardware hash or Windows product ID is available for every selected device. Registration can still fail.</p>}
        <Button variant="outline" disabled={busy || uncertain} onClick={() => { setReview(null); setConfirmed(false) }}>Change target</Button>
      </> : <>
        <label>
          <span className="field-label">Destination group</span>
          <select className="ui-input" value={create ? "//new" : target} disabled={busy}
            onChange={event => {
              const next = event.target.value
              setCreate(next === "//new")
              setTarget(next === "//new" ? "" : next)
              setError("")
            }}>
            <option value="" disabled>Choose a group</option>
            {targets.map(group => <option key={group.deviceGroupId} value={group.deviceGroupId}>{group.deviceGroupName}</option>)}
            <option value="//new">Create new group…</option>
          </select>
        </label>
        {create && <label>
          <span className="field-label">New group name</span>
          <input className="ui-input" value={target} onChange={event => setTarget(event.target.value)} disabled={busy}
            aria-invalid={duplicate} aria-describedby="move-reason" autoComplete="off" />
        </label>}
        <p className="field-helper-text">{create ? "The group is created with the devices you move." : "Current groups are excluded."}</p>
        <details><summary>Selected devices ({devices.length})</summary>
          {devices.map(device => <p key={device.id}>{device.serialNumber || device.id} · {device.deviceGroupName}</p>)}
        </details>
      </>}
      {error ? <p className="field-error-text" role="alert">{error}</p> : null}
    </div>
  </Modal>
}
