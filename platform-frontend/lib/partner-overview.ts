import { formatDate, viennaDayNumber } from "./datetime.ts"
import { buildLinks, type NavigationInput } from "./navigation.ts"
import { recoveryAttention, storedAttention, type AttentionItem, type AttentionSnapshot } from "./overview-attention.ts"
import { deviceSyncFailed } from "./customers.ts"
import type { CustomerListItem } from "../types/customers"

export type Setup = Record<"connected" | "customer" | "synced" | "prices" | "backup" | "signIn" | "approved", boolean | null> & { configured: boolean; missingExpiry?: boolean | null }
export type StoredOverview = Parameters<typeof storedAttention>[0]

export function needsSetup(setup: Setup) {
  return setup.missingExpiry === true || ![setup.connected, setup.customer, setup.synced, setup.backup].every(value => value === true)
}

export function prioritize(items: AttentionItem[], readAt?: string) {
  for (const item of items) {
    if (!item.due || !readAt || !Number.isFinite(Date.parse(item.due))) continue
    const days = Date.parse(item.due) / 86_400_000 - viennaDayNumber(Date.parse(readAt))
    const remaining = days === 0 ? "today" : days === 1 ? "tomorrow" : `in ${days} days`
    item.text += ` Next date ${formatDate(item.due)} (${remaining}).`
  }
  const rank = (item: AttentionItem) => item.state === "error" ? 0
    : /:(access|requests|to-order|renewal-review|renewal-due):/.test(item.id) ? 1 : item.due ? 3 : 2
  return items.sort((a, b) => rank(a) - rank(b) || (a.due ?? "").localeCompare(b.due ?? ""))
}

type OverviewCustomer = Pick<CustomerListItem, "id" | "name" | "status" | "allowedModules" | "autopilotPartnerCenterLastFailedAt" | "autopilotPartnerCenterLastSyncedAt">
export type CustomerFigures = {
  groups: { ids: string[]; status: string; devices: boolean; licenses: boolean }[]
  active: number
  single: Pick<CustomerListItem, "id" | "name" | "status"> | null
  registered: number | null
  failures: Pick<CustomerListItem, "id" | "name" | "status" | "autopilotPartnerCenterLastFailedAt">[]
}

export function deviceIssue(customer: OverviewCustomer, scope: NavigationInput): AttentionItem[] {
  if (!customer.allowedModules.includes("autopilot") || !deviceSyncFailed(customer)) return []
  const links = buildLinks({ ...scope, customerId: customer.id })
  const admin = scope.roles.includes("Partner.Admin")
  return [{ customer: customer.name, id: customer.id + ":device-sync:" + customer.autopilotPartnerCenterLastFailedAt,
    state: "error", text: "Device sync failed. Check the last sync and try again.",
    href: admin ? links.customer + "#sync" : links.devices, action: admin ? "Review device sync" : "Open devices" }]
}

export function partnerSummary(source: CustomerListItem[] | CustomerFigures, data: StoredOverview | null, scope: NavigationInput, accessPaused: boolean | null = false): { active: number; registered: number | null; outdated: number; orders: number | null; snapshot: AttentionSnapshot } {
  const names = new Map(Array.isArray(data?.customers) ? data.customers.map(c => [c.id, c.name]) : [])
  const customers: OverviewCustomer[] = Array.isArray(source) ? source : source.groups.flatMap(group => group.ids.map(id => ({
    id, status: group.status, name: names.get(id) ?? "",
    allowedModules: [...(group.devices ? ["autopilot"] : []), ...(group.licenses ? ["licenses"] : [])],
  })))
  const active = customers.filter(c => c.status === "active")
  const devices = Array.isArray(source) ? source.filter(c => c.status === "active" && c.allowedModules.includes("autopilot")) : []
  const registered = devices.length && devices.every(c => c.autopilotPartnerCenterLastSyncedAt && Number.isInteger(c.autopilotPartnerCenterDeviceCount))
    ? devices.reduce((sum, c) => sum + c.autopilotPartnerCenterDeviceCount, 0) : null
  // The pause has its own read, so it stays on top even when the other alerts are unavailable.
  const paused = accessPaused === false ? [] : [recoveryAttention(buildLinks(scope), accessPaused)]
  const failures = Array.isArray(source) ? source.filter(c => c.allowedModules.includes("autopilot") && deviceSyncFailed(c))
    : source.failures.map(c => ({ ...c, allowedModules: ["autopilot"] }))
  const issues = failures.flatMap(c => deviceIssue(c, scope))
  const failed = new Set(failures.map(c => c.id))
  const figures = { active: active.length, registered: Array.isArray(source) ? registered : source.registered,
    outdated: failures.filter(c => c.status === "active").length }
  try {
    if (!data) throw new Error("Missing alerts")
    const rows = new Map(data.customers.map(c => [c.id, c]))
    if (rows.size !== customers.length || data.customers.length !== customers.length ||
        customers.some(c => rows.get(c.id)?.status !== c.status)) throw new Error("Customer list changed")
    const snapshot = storedAttention({ ...data, accessPaused: false }, scope)
    const orders = active.reduce((sum, c) => {
      const licenses = rows.get(c.id)?.licenses
      if (licenses?.waiting == null || licenses.toOrder == null || !Number.isInteger(licenses.waiting) || !Number.isInteger(licenses.toOrder)) throw new Error("Missing order counts")
      return sum + licenses.waiting + licenses.toOrder
    }, 0)
    const missing = active.flatMap(c => {
      const row = rows.get(c.id)!
      const areas = [
        c.allowedModules.includes("autopilot") && !row.devices?.syncedAt && !failed.has(c.id) && "Devices",
        (c.allowedModules.includes("licenses") || c.allowedModules.includes("azure")) && !row.licenses?.licensesLastSyncSuccessAt && "Licenses",
      ].filter(Boolean)
      return areas.length ? [{ id: c.id + ":unsynced", state: "attention" as const, customer: c.name, transient: true as const,
        text: "No saved sync for " + areas.join(" and ") + ".", href: buildLinks({ ...scope, customerId: c.id }).customer + "#sync", action: "Review sync" }] : []
    })
    return { ...figures, orders, snapshot: { ...snapshot, items: [...paused, ...prioritize([...issues, ...snapshot.items, ...missing], data.readAt)] } }
  } catch {
    return { ...figures, orders: null, snapshot: { items: [...paused, ...issues, { id: "alerts-unavailable", transient: true as const,
      state: "error" as const, text: "Could not check requests and service alerts. Reload Overview to try again.",
      action: "Reload Overview", href: buildLinks({ ...scope, customerId: "all" }).overview }] } }
  }
}
