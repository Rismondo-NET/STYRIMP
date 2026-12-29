/** Protect text cells when spreadsheet software opens an exported CSV. */
export function escapeExportCsvCell(value: string): string {
  // Ignore leading whitespace/control characters when checking formula prefixes.
  const safeValue = /^[\u0000-\u001f\u007f]|^[\s\u0000-\u001f\u007f]*[=+\-@]/u.test(value) ? "'" + value : value
  return '"' + safeValue.replaceAll('"', '""') + '"'
}

import type { AutopilotDevice } from "../types/autopilot"

export function buildAutopilotExportCsv(rows: AutopilotDevice[]): string {
  const header = ["Serial number", "Manufacturer", "Model", "Windows Product ID", "Hardware hash", "Device Group", "Registration", "Uploaded date (UTC)", "Profile / policy", "Source", "Snapshot synced at (UTC)"]
  const cells = rows.map((device) => [
    device.serialNumber || "", device.manufacturer || "", device.model || "",
    device.productKeyPresent ? "Present" : "Not available", device.hardwareHashPresent ? "Present" : "Not available",
    device.deviceGroupName || device.deviceGroupId,
    device.profileId || device.policyId ? "Assigned" : device.hardwareHashPresent ? "Hash present" : device.productKeyPresent ? "Key present" : "Registered",
    device.uploadedDate || "", [device.profileId, device.policyId].filter(Boolean).join(" / ") || "Not assigned",
    device.snapshotSyncedAt ? "Last synced Partner Center data" : "Partner Center", device.snapshotSyncedAt || "",
  ])
  return [header, ...cells].map((row) => row.map(escapeExportCsvCell).join(",")).join("\n")
}
