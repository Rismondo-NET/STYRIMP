import { selectCustomer } from "@/lib/customer-selection"
import type { DeviceOperation, DeviceProgress } from "@/lib/autopilot-operations"
import { previewCustomers } from "@/components/licenses/preview-fixtures"
import type { AutopilotCapabilitiesResponse, AutopilotDevice, AutopilotDeviceGroup } from "@/types/autopilot"
import type { CustomerProvisionedUser } from "@/types/customers"

export const autopilotCustomers = [...previewCustomers, {
  ...previewCustomers[0], id: "cust-preview-2", name: "Fabrikam Services", tenantId: "00000000-0000-0000-0000-000000000003",
  emailDomain: "fabrikam.example", status: "suspended", allowedModules: ["autopilot"],
  autopilotPartnerCenterSyncEnabled: false, autopilotPartnerCenterDeviceCount: 8,
  autopilotPartnerCenterSyncEligibleDeviceCount: 5, autopilotPartnerCenterLastSyncedAt: undefined,
}]

export function previewScope(requested?: string) {
  const customerId = requested ? selectCustomer(autopilotCustomers, requested).customer?.id : undefined
  return { customers: autopilotCustomers, customerId, unavailableId: customerId ? undefined : requested }
}

export const switcherPreviewCustomers = [...autopilotCustomers, ...[
  "Alpine Services", "Bluebird Retail", "Cedar Logistics", "Northwind Research", "Tailspin Toys", "Woodgrove Bank",
].map((name, index) => ({
  ...previewCustomers[0], id: `cust-switcher-${index}`, name,
  tenantId: `00000000-0000-0000-0000-${String(index + 10).padStart(12, "0")}`,
}))]

export const softwareCustomers = switcherPreviewCustomers.slice(0, 5)

export const customerUsers: Record<string, CustomerProvisionedUser[]> = {
  "cust-1": [
    { userId: "preview-user", accountSource: "customer", approvalStatus: "Approved", hasContactEmail: true, requestUpdatesEnabled: true, entraOid: "00000000-0000-0000-0000-000000000002", displayName: "Ava Richter", email: "ava@contoso.example", role: "Customer.DeviceOperator" },
    { userId: "preview-user-2", accountSource: "guest", guestSuspended: true, hasContactEmail: false, requestUpdatesEnabled: true, entraOid: "00000000-0000-0000-0000-000000000004", displayName: "Noah Fischer", email: "noah@contoso.example", role: "Customer.Viewer" },
  ],
  "cust-preview-2": [
    { userId: "preview-user-3", hasContactEmail: true, requestUpdatesEnabled: true, entraOid: "00000000-0000-0000-0000-000000000005", displayName: "Mia Weber", email: "mia@fabrikam.example", role: "Customer.Viewer" },
  ],
}

export const capabilities: AutopilotCapabilitiesResponse = {
  canReadDeviceGroups: true, canReadDevices: true, canUploadToExistingDeviceGroup: true,
  canCreateDeviceGroup: true, canRemoveDevices: true, canMoveDevicesBetweenGroups: false,
  canRenameDeviceGroup: false, notes: [],
}
const operations: DeviceOperation[] = [
  { operationId: "preview-active", kind: "upload", status: "importing", total: 24, succeeded: 16, failed: 0, createdAt: "2026-04-20T14:30:00Z" },
  { operationId: "preview-failed", kind: "upload", status: "failed", total: 4, succeeded: 2, failed: 2, createdAt: "2026-04-20T13:15:00Z" },
  { operationId: "preview-manual", kind: "move", status: "submitted", total: 2, succeeded: 0, failed: 0, createdAt: "2026-04-20T13:00:00Z" },
  { operationId: "preview-move", kind: "move", status: "completed", total: 2, succeeded: 2, failed: 0, createdAt: "2026-04-20T12:30:00Z" },
  { operationId: "preview-upload", kind: "upload", status: "completed", total: 2, succeeded: 2, failed: 0, createdAt: "2026-04-19T08:15:00Z" },
]
function operationDetail(operation: DeviceOperation): DeviceProgress {
  const move = operation.kind === "move"
  return { operation, results: Array.from({ length: operation.total }, (_, index) => {
    const status = index < operation.succeeded ? move ? "moved" : "success" :
      operation.status === "failed" ? index === 2 ? "failed" : "unconfirmed" : "submitted"
    return {
      row: index + 1, deviceId: null, serialNumber: "PREVIEW-00" + (index + 1),
      sourceDeviceGroupId: move ? "preview-office" : null, targetDeviceGroupId: "preview-field", status,
      message: status === "failed" ? "Check the manufacturer and model." : null, notProven: false,
    }
  }) }
}
export const groups: AutopilotDeviceGroup[] = [
  { deviceGroupId: "preview-office", deviceGroupName: "Office laptops", createdAt: "2026-04-18T09:00:00Z", deviceCount: 8, source: "partner_center" },
  { deviceGroupId: "preview-field", deviceGroupName: "Field devices", createdAt: "2026-04-19T09:00:00Z", deviceCount: 8, source: "partner_center" },
]
export const devices: AutopilotDevice[] = Array.from({ length: 16 }, (_, i) => ({
  id: `preview-device-${i + 1}`, serialNumber: `CONTOSO-${String(i + 1).padStart(4, "0")}`,
  productKeyPresent: i % 3 === 0, hardwareHashPresent: i % 3 !== 0 && i % 4 !== 1,
  manufacturer: i % 2 ? "Lenovo" : "Dell", model: i % 2 ? "ThinkPad T14" : "Latitude 5450",
  deviceGroupId: groups[i % 2].deviceGroupId, deviceGroupName: groups[i % 2].deviceGroupName,
  uploadedBy: "operator@contoso.example", uploadedDate: "2026-04-20T12:00:00Z",
  policyId: null, profileId: i % 3 ? "preview-profile" : null, source: "partner_center",
}))

// A closed in-memory transport: unknown reads and all writes stay local.
export const fixtureRequest: typeof fetch = async (input, init) => {
  const path = new URL(String(input), "http://preview.invalid").pathname
  if (init?.method && init.method !== "GET") {
    return Response.json({ message: "Preview only. Changes are disabled." }, { status: 403 })
  }
  if (path === "/api/admin/customers") return Response.json(autopilotCustomers)
  const customer = autopilotCustomers.find(entry => path === `/api/admin/customers/${entry.id}`)
  if (customer) return Response.json({ customer, users: customerUsers[customer.id] || [] })
  if (path.endsWith("/capabilities")) return Response.json(capabilities)
  const operation = path.match(/customers\/([^/]+)\/.*\/operations(\/.+)?$/)
  // Only the first customer has uploads and moves, so the empty state can be seen too.
  if (operation?.[2]) {
    const item = operations.find(item => operation[2] === "/" + item.operationId)
    return item && operation[1] === autopilotCustomers[0].id ? Response.json(operationDetail(item)) : Response.json({}, { status: 404 })
  }
  if (operation) return Response.json({ items: operation[1] === autopilotCustomers[0].id ? operations : [] })
  if (path.endsWith("/device-groups")) return Response.json({ items: groups, totalCount: groups.length })
  if (path.endsWith("/devices")) return Response.json({ items: devices, totalCount: devices.length, deviceGroupCount: groups.length, nextCursor: null, hasMore: false, message: null })
  return Response.json({ message: "No fixture is available for this preview action." }, { status: 404 })
}

const inventoryDevices = Array.from({ length: 120 }, (_, index) => ({
  ...devices[index % devices.length],
  id: `device-${index + 1}`,
  serialNumber: `DEMO-${String(index + 1).padStart(3, "0")}`,
}))

export const inventoryRequest: typeof fetch = async (input, init) => {
  const path = new URL(String(input), "http://preview.invalid").pathname
  if (init?.method === "POST" && (path.endsWith("/moves/preflight") || path.endsWith("/moves"))) {
    const data = JSON.parse(String(init.body))
    const ids = data.devices.map((item: { deviceId: string }) => item.deviceId)
    if (data.createTarget !== false || !groups.some(group => group.deviceGroupId === data.targetDeviceGroupId))
      return Response.json({}, { status: 409 })
    if (path.endsWith("/preflight")) return Response.json({ notProvenDeviceIds: ids })
    if (ids.length === 3) return new Response(null, { status: 502 })
    if (!data.confirmNotProven) return Response.json({}, { status: 400 })
    return Response.json({ operationId: "preview-move" }, { status: 202 })
  }
  if (!init?.method || init.method === "GET") {
    if (path.endsWith("/devices")) return Response.json({ items: inventoryDevices, totalCount: inventoryDevices.length,
      deviceGroupCount: groups.length, nextCursor: null, hasMore: false, message: null })
    if (path.endsWith("/capabilities")) return Response.json({ ...capabilities, canMoveDevicesBetweenGroups: true })
    if (path.endsWith("/device-groups")) return Response.json({ items: groups.map(group => ({ ...group, deviceCount: 60 })), totalCount: groups.length })
  }
  return fixtureRequest(input, init)
}

export function registrationRequest(state: string | null): typeof fetch {
  let submissions = 0
  let failRefresh = false
  return async (input, init) => {
    const path = new URL(String(input), "http://preview.invalid").pathname
    if (init?.method === "POST" && (path.endsWith("/devices/upload") || path.endsWith("/device-groups"))) {
      if (state === "registration-review") {
        submissions++
        if (submissions === 1) return Response.json({ error: { code: "PARTNER_CENTER_NOT_SENT", message: "No change was sent. Check access." } }, { status: 502 })
        if (submissions <= 4) return new Response("No JSON", { status: [401, 413, 400][submissions - 2] })
        if (submissions === 5) return new Response("", { status: 429, headers: { "Retry-After": "2" } })
        if (submissions === 6) {
          failRefresh = true
          return new Response("", { status: 503 })
        }
        return Response.json({ operationId: "preview-upload", status: "completed" })
      }
      // The browser check answers when it is ready, to leave the page while the request runs.
      if (state === "held") return new Promise<Response>(resolve => window.addEventListener("styrimp:preview-answer", () =>
        resolve(Response.json({ operationId: "preview-upload", status: "accepted" }, { status: 202 })), { once: true }))
      if (state === "row-errors") return Response.json({ error: {
        message: "Review these devices.", details: [
          { rowNumber: 2, message: "Already in another device group. Check the serial number." },
          { rowNumber: 3, message: "Already in this device group. Remove this row." },
        ],
      } }, { status: 409 })
      if (["accepted", "one-group", "no-groups"].includes(state ?? "")) {
        return Response.json({ operationId: "preview-upload", status: "accepted" }, { status: 202 })
      }
    }
    if (!init?.method || init.method === "GET") {
      if (failRefresh && path.endsWith("/devices")) {
        failRefresh = false
        return Response.json({}, { status: 503 })
      }
      if (state === "writes-off" && path.endsWith("/capabilities"))
        return Response.json({ ...capabilities, canUploadToExistingDeviceGroup: false, canCreateDeviceGroup: false, canRemoveDevices: false })
      if (state === "one-group" || state === "no-groups") {
        const list = groups.slice(0, state === "one-group" ? 1 : 0)
        if (path.endsWith("/device-groups")) return Response.json({ items: list, totalCount: list.length })
        const items = devices.filter(device => device.deviceGroupId === list[0]?.deviceGroupId)
        if (path.endsWith("/devices")) return Response.json({ items, totalCount: items.length, hasMore: false, nextCursor: null, deviceGroupCount: list.length })
      }
    }
    return fixtureRequest(input, init)
  }
}
