import type { AutopilotDevicesResponse, OverviewDevices } from "../types/autopilot"
import type { LicenseCommerceActionSummary, LicenseSubscriptionSummaryItem } from "../types/customers"

export function awaitsApproval(action: LicenseCommerceActionSummary) {
  return ["pending_approval", "renewal_pending", "blocked_provider_writes_disabled", "pending_confirmation", "draft"].includes(action.status.trim().toLowerCase())
}

/** Approved and waiting for a person to place or schedule it, also for a request at renewal. */
export function isApprovedRequest(action: LicenseCommerceActionSummary) {
  return ["approved", "renewal_approved"].includes(action.status.trim().toLowerCase())
}

export function isOpenLicenseRequest(action: LicenseCommerceActionSummary) {
  const status = action.status.trim().toLowerCase()
  return !status.includes("completed") && !["executed", "success", "failed", "error", "cancelled", "canceled", "rejected"].includes(status)
}

export function activeSubscriptions(items: LicenseSubscriptionSummaryItem[]) {
  return items.filter(item => item.status?.trim().toLowerCase() === "active")
    .sort((a, b) => (b.quantity ?? -1) - (a.quantity ?? -1))
}

export function recentDevices(data: AutopilotDevicesResponse | null) {
  const timestamp = (value: string | null) => value && Number.isFinite(Date.parse(value)) ? Date.parse(value) : -Infinity
  return [...(data?.items ?? [])].sort((a, b) => timestamp(b.uploadedDate) - timestamp(a.uploadedDate)).slice(0, 5)
}

export function registrationHealth(data: OverviewDevices | null) {
  if (!data) return "Registration health unavailable"
  const devices = data.items
  const partial = data.hasMore || Boolean(data.message) || Boolean(data.unavailableDeviceGroups?.length) || devices.some(device => Boolean(device.snapshotSyncedAt))
  const oem = devices.filter(device => !device.hardwareHashPresent && !device.productKeyPresent && device.serialNumber && device.manufacturer && device.model).length
  const unknown = devices.filter(device => !device.hardwareHashPresent && !device.productKeyPresent && !(device.serialNumber && device.manufacturer && device.model)).length
  const scope = partial ? `Of ${devices.length} loaded devices` : `${devices.length} ${devices.length === 1 ? "device" : "devices"}`
  if (!devices.length) return partial ? "Registration health unavailable" : "No devices yet"
  return `${scope} · ${[oem ? `${oem} identified only by serial number, manufacturer and model` : "", unknown ? `${unknown} with identity not returned` : ""].filter(Boolean).join("; ") || "all registered"}`
}
