import { formatDate, parseDate, viennaTime } from "./datetime.ts"
import { buildConsoleLinks, customerActivityAreas, type NavigationInput } from "./navigation.ts"

export const areas = {
  devices: "Devices", licenses: "Licenses", billing: "Billing", customers: "Customers", users: "Users", settings: "Settings", other: "Other",
}

export const results = {
  requested: "Started", success: "Succeeded", failure: "Failed", partial: "Partial", prepared: "Prepared", skipped: "Skipped", unknown: "Unknown",
}

export type ActivityItem = {
  id: string
  createdAt: string
  actor: string
  area: keyof typeof areas
  result: keyof typeof results
  message: string
  target: string | null
  customerId?: string
  requestId?: string
  customerName?: string
  destination: "overview" | "devices" | "orders" | "subscriptions" | "settings" | "general" | "notifications" | "certificate" | "api" | "backups" | "updates" | "billing" | "region" | "priceLists" | "markup" | null
}

/** Requests are the only history of a customer that has Azure but not Licenses. */
const azureOnly = (input: NavigationInput) => input.variant === "customer" && Boolean(input.azureEnabled) && !input.licensesEnabled

export function areaLabel(input: NavigationInput, area: keyof typeof areas) {
  return area === "licenses" && azureOnly(input) ? "Azure" : areas[area]
}

/** Partner administrators filter by every area, partner device operators only read devices. Customer users see the areas their role opens. */
export function visibleAreas(input: NavigationInput) {
  const customer: Partial<Record<keyof typeof areas, boolean>> = customerActivityAreas(input)
  return (Object.keys(areas) as (keyof typeof areas)[]).filter((key) => input.variant === "admin"
    ? key === "devices" || input.roles.includes("Partner.Admin") : customer[key]).map((key) => [key, areaLabel(input, key)] as const)
}

export type ActivityPageData = { items: ActivityItem[]; nextCursor: string | null }

export function activityHref(input: NavigationInput, item: ActivityItem) {
  const { destination, customerId } = item
  if (!destination) return
  const admin = input.variant === "admin"
  const platform = destination === "settings" || destination === "general" || destination === "notifications" || destination === "certificate" || destination === "api" || destination === "backups" || destination === "updates" || destination === "region" || destination === "priceLists" || destination === "markup"
  if (platform && (!admin || !input.roles.includes("Partner.Admin"))) return
  if (admin && !customerId && !platform && destination !== "billing") return
  if (!admin && destination === "devices" && !input.autopilotEnabled) return
  if (destination === "orders" && azureOnly(input)) {
    const query = item.requestId ? "?requestId=" + encodeURIComponent(item.requestId) : ""
    return `${buildConsoleLinks(input).azure}${query}#requests`
  }
  if (!admin && (destination === "orders" || destination === "subscriptions") && !input.licensesEnabled) return
  const href = buildConsoleLinks({ ...input, customerId: customerId ?? input.customerId })[destination]
  return destination === "orders" && item.requestId ? href + (href.includes("?") ? "&" : "?") + "requestId=" + encodeURIComponent(item.requestId) : href
}

export function activityByDay(items: ActivityItem[]) {
  const groups = new Map<string, ActivityItem[]>()
  for (const item of items) {
    const day = formatDate(item.createdAt)
    const group = groups.get(day)
    if (group) group.push(item)
    else groups.set(day, [item])
  }
  return Array.from(groups)
}

// Keep existing ISO calendar links readable. Input is always a Vienna calendar date.
export function activityDate(value: string | null) {
  return value?.replace(/^(\d{4})-(\d{2})-(\d{2})$/, "$3.$2.$1") ?? ""
}

function dateBoundary(value: string, nextDay: boolean) {
  const date = parseDate(activityDate(value))
  if (!date) throw new RangeError()
  return viennaTime(date, "00:00", nextDay ? 1 : 0)
}

export function activityPath(variant: NavigationInput["variant"], customerId: string | null | undefined, filters: string, cursor?: string | null) {
  const query = new URLSearchParams(filters)
  query.delete("customerId")
  if (variant === "admin") {
    if (customerId) query.set("customerId", customerId)
  } else if (!customerId) throw new RangeError()
  for (const key of ["from", "to"]) {
    if (query.has(key)) query.set(key, dateBoundary(query.get(key)!, key === "to"))
  }
  if (cursor) query.set("cursor", cursor)
  const base = variant === "admin" ? "admin" : `customers/${encodeURIComponent(customerId!)}`
  return `/api/v1/${base}/activity${query.size ? "?" + query : ""}`
}
