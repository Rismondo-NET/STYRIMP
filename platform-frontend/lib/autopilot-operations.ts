import type { AutopilotDevice } from "../types/autopilot"

export type DeviceOperation = {
  operationId: string
  kind: "move" | "upload"
  status: "importing" | "completed" | "failed" | "submitted"
  total: number
  succeeded: number
  failed: number
  createdAt: string
}

export type DeviceProgress = {
  operation: DeviceOperation
  results: {
    row: number
    deviceId: string | null
    serialNumber: string
    sourceDeviceGroupId: string | null
    targetDeviceGroupId: string
    status: string
    message: string | null
    notProven: boolean
  }[]
}

export function moveRequest(devices: AutopilotDevice[], target: string, createTarget: boolean, confirmNotProven: boolean) {
  return {
    devices: devices.map(({ id, deviceGroupId }) => ({ deviceId: id, sourceDeviceGroupId: deviceGroupId })),
    targetDeviceGroupId: target.trim(),
    createTarget,
    confirmNotProven,
  }
}

export function operationLabel(operation: DeviceOperation) {
  const name = operation.kind === "move" ? "Move" : "Upload"
  const progress = operation.succeeded + operation.failed
  if (operation.status === "importing") return `${name} in progress · ${progress} of ${operation.total} checked`
  if (operation.status === "submitted") return `${name} submitted · awaiting results`
  if (operation.status === "failed") return `${name} needs attention · ${operation.succeeded} of ${operation.total} succeeded`
  return `${name} completed · ${operation.succeeded} of ${operation.total} succeeded`
}

const labels: Record<string, string> = {
  pending: "Waiting",
  removing: "Checking removal",
  removed: "Removed",
  registration_sent: "Checking registration",
  registering: "Registering",
  checking_registration: "Checking Device Group",
  profile_sent: "Checking profile",
  assigning: "Assigning profile",
  checking_profile: "Checking profile",
  restoring: "Restoring",
  restored: "Restored",
  restore_failed: "Restore failed",
  moved: "Moved",
  skipped: "Skipped",
  submitted: "Submitted",
  success: "Registered",
  failed: "Failed",
  unconfirmed: "Unconfirmed",
}

export function resultLabel(status: string) {
  return Object.hasOwn(labels, status) ? labels[status] : "Unconfirmed"
}

export const unknownWrite = "The outcome is unknown. Refresh the device list and check Operations before trying again."

export const unknownRemoval = "The outcome is unknown. Refresh the device list and check Activity before trying again."

// The API reports these codes only when nothing was changed.
const notSent = new Set(["PARTNER_CENTER_AUTHORIZATION_FAILED", "PARTNER_CENTER_NOT_SENT"])

export function notConfirmed(status: number, payload: unknown) {
  return status === 408 || (status >= 500 && !notSent.has((payload as { error?: { code?: string } } | null)?.error?.code ?? ""))
}

export function uploadFailures(details: unknown) {
  if (!Array.isArray(details)) return []
  return details.flatMap(row => Number.isInteger(row?.rowNumber) && typeof row.message === "string"
    ? [`Row ${row.rowNumber}${row.serialNumber ? " · " + row.serialNumber : ""} · ${row.message}`] : [])
}

/** The header holds seconds or a date. Without a usable value the API waits 30 seconds. */
export function retrySeconds(header: string | null) {
  const seconds = Number(header ?? NaN)
  if (header?.trim() && Number.isFinite(seconds)) return seconds
  const until = Date.parse(header ?? "")
  return Number.isNaN(until) ? 30 : (until - Date.now()) / 1000
}

/** Stop sending chunks after an uncertain write or once the server stopped. Keep every device without an explicit success selected. */
export async function removeDevices(devices: AutopilotDevice[], base: string, send: typeof fetch) {
  const groups = new Map<string, AutopilotDevice[]>()
  for (const device of devices) {
    const group = groups.get(device.deviceGroupId) ?? []
    group.push(device)
    groups.set(device.deviceGroupId, group)
  }

  const removed = new Set<string>()
  const failures: string[] = []
  const notes = new Set<string>()
  let uncertain = false
  let stopped = false
  const limited = (seconds: number) =>
    notes.add(`Partner Center limits requests. Try again in ${Math.max(1, Math.ceil(seconds / 60))} min.`)
  for (const [id, group] of groups) {
    for (let offset = 0; offset < group.length; offset += 100) {
      const chunk = group.slice(offset, offset + 100)
      if (uncertain || stopped) {
        for (const device of chunk) failures.push(`${device.serialNumber || device.id} · Not attempted`)
        continue
      }
      try {
        const response = await send(`${base}/device-groups/${encodeURIComponent(id)}/devices`, {
          method: "DELETE", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ deviceIds: chunk.map(device => device.id) }),
        })
        const data = await response.json()
        if (!response.ok) {
          if (notConfirmed(response.status, data)) throw new Error()
          if (response.status === 429 || notSent.has(data?.error?.code)) stopped = true
          if (response.status === 429) limited(retrySeconds(response.headers.get("retry-after")))
          const reason = data?.error?.message || data?.message || "Removal refused. Check the device."
          for (const device of chunk) failures.push(`${device.serialNumber || device.id} · ${reason}`)
          continue
        }
        if (!Array.isArray(data?.results)) throw new Error()
        for (const note of data.notes ?? []) notes.add(note)
        if (Number.isFinite(data.retryAfterSeconds)) {
          stopped = true
          limited(data.retryAfterSeconds)
        }
        for (const device of chunk) {
          const results = data.results.filter((item: { deviceId?: string } | null) => item?.deviceId === device.id)
          const result = results.length === 1 ? results[0] : null
          if (result?.status === "success") removed.add(device.id)
          else {
            if (result?.status === "not_attempted") stopped = true
            else if (result?.status !== "failed") uncertain = true
            failures.push(`${device.serialNumber || device.id} · ${result?.message || "Outcome unknown"}`)
          }
        }
      } catch {
        uncertain = true
        for (const device of chunk) failures.push(`${device.serialNumber || device.id} · Outcome unknown`)
      }
    }
  }
  return { removed, failures, notes, uncertain }
}

// The summary's failed count includes restored, skipped and unconfirmed devices.
export function resultCounts(rows: Pick<DeviceProgress["results"][number], "status">[]) {
  return {
    failed: rows.filter(row => row.status === "failed" || row.status === "restore_failed").length,
    restored: rows.filter(row => row.status === "restored").length,
    skipped: rows.filter(row => row.status === "skipped").length,
    unconfirmed: rows.filter(row => resultLabel(row.status) === "Unconfirmed").length,
  }
}
