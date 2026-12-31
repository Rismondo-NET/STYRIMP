import { collectAutopilotDevicePages } from "@/lib/autopilot-data"
import { InternalApiError, fetchInternalJson } from "@/lib/internal-api"
import type { Result } from "@/lib/overview"
import type { AttentionLicenses } from "@/lib/overview-attention"
import type { AutopilotCapabilitiesResponse, AutopilotDevicesResponse, OverviewDevices } from "@/types/autopilot"
import type { LicenseCommerceActionSummary, LicenseSubscriptionSummaryItem } from "@/types/customers"
import type { ModuleManifestItem } from "@/types/modules"

const nothing = { data: null, error: null }

export async function loadOptionalJson<T>(path: string): Promise<Result<T>> {
  try {
    return { data: await fetchInternalJson<T>(path), error: null }
  } catch (error) {
    return { data: null, error: error instanceof InternalApiError ? error.message : "Could not load this data right now." }
  }
}

async function loadLiveDevices(base: string): Promise<Result<AutopilotDevicesResponse>> {
  const path = `${base}/devices/autopilot/devices?limit=200`
  let firstPage: AutopilotDevicesResponse | null = null
  try {
    const inventory = await collectAutopilotDevicePages(async cursor => {
      const page = await fetchInternalJson<AutopilotDevicesResponse>(cursor ? `${path}&cursor=${encodeURIComponent(cursor)}` : path)
      if (!cursor) firstPage = page
      return page
    })
    return { data: { ...inventory, hasMore: false, nextCursor: null }, error: null }
  } catch (error) {
    if (!firstPage) return { data: null, error: error instanceof InternalApiError ? error.message : "Could not load this data right now." }
    return { data: firstPage, error: "The device inventory could not finish loading." }
  }
}

// The page renders again when the licenses were refreshed. That must not read every device group a second time.
const recentLive = new Map<string, { until: number; result: Result<AutopilotDevicesResponse> }>()

/** The stored copy answers at once. Without one, or when nothing keeps it current, the live list is read. */
async function loadDevices(base: string, customerId: string): Promise<Result<OverviewDevices>> {
  const stored = await loadOptionalJson<OverviewDevices>(`/api/v1/customers/${encodeURIComponent(customerId)}/devices/overview`)
  // The stored read also checked this user's access, so nothing below runs without it.
  if (!stored.data || (stored.data.syncedAt && stored.data.automatic !== false)) return stored
  const now = Date.now()
  for (const [key, { until }] of recentLive) if (until <= now) recentLive.delete(key)
  const recent = recentLive.get(base)
  if (recent) return recent.result
  const result = await loadLiveDevices(base)
  if (result.data && !result.error && !result.data.unavailableDeviceGroups?.length) recentLive.set(base, { until: Date.now() + 60_000, result })
  return result
}

/** The modules of the signed-in customer. When they cannot be read, Autopilot is undefined: Devices stays reachable, the server decides, and no action is offered. */
export async function loadModuleAccess() {
  const { data, error } = await loadOptionalJson<ModuleManifestItem[]>("/api/v1/modules")
  const enabled = (key: string) => data?.some((item) => item.key === key && item.enabled)
  return { licensesEnabled: enabled("licenses") ?? false, azureEnabled: enabled("azure") === true, billingEnabled: !!(enabled("costs") || enabled("azure-costs") || enabled("invoices")), invoices: !!enabled("invoices"),
    licenseBilling: !!enabled("costs"), azureBilling: !!enabled("azure-costs"), pricesEnabled: enabled("prices") === true, changesEnabled: enabled("change-requests") === true, autopilotEnabled: data ? Boolean(enabled("autopilot")) : undefined, moduleError: error }
}

type ScopedAlerts = { readAt: string; customers: { id: string; licenses: AttentionLicenses | null }[] }
type OverviewScope = { audience: "customer" | "partner"; customerId: string; licensesEnabled: boolean; azureEnabled?: boolean; autopilotEnabled?: boolean; viewLicenses?: boolean }

/** Customer users read their own scope. Partner users read one customer through the partner routes. */
export async function loadOverview({ audience, customerId, licensesEnabled, azureEnabled, autopilotEnabled = true, viewLicenses = true }: OverviewScope) {
  const base = `/api/v1/${audience === "partner" ? "admin/" : ""}customers/${encodeURIComponent(customerId)}`
  // Partner Orders already includes Azure, even when both customer portal modules are off.
  const readLicenses = viewLicenses && (audience === "partner" || licensesEnabled)
  const [capabilities, devices, subscriptions, requests, alerts] = await Promise.all([
    autopilotEnabled ? loadOptionalJson<AutopilotCapabilitiesResponse>(`${base}/devices/autopilot/capabilities`) : nothing,
    !autopilotEnabled ? nothing : audience === "partner"
      ? loadOptionalJson<OverviewDevices>(`/api/v1/customers/${encodeURIComponent(customerId)}/devices/overview`)
      : loadDevices(base, customerId),
    readLicenses ? loadOptionalJson<LicenseSubscriptionSummaryItem[]>(`${base}/licenses/subscriptions`) : nothing,
    readLicenses || (viewLicenses && azureEnabled) ? loadOptionalJson<LicenseCommerceActionSummary[]>(`${base}/${readLicenses ? "licenses" : "azure"}/actions`) : nothing,
    // Use the same snapshot of subscription, order and sync facts as the all-customer list.
    audience === "partner" && readLicenses ? loadOptionalJson<ScopedAlerts>(`/api/v1/customers/${encodeURIComponent(customerId)}/attention`) : nothing,
  ])
  const row = alerts.data?.customers?.length === 1 ? alerts.data.customers[0] : null
  const scoped = row?.id === customerId ? row.licenses ?? null : null
  const alertLicenses = audience === "partner" && readLicenses ? scoped : undefined
  return { readAt: alerts.data?.readAt ?? new Date().toISOString(), canRegisterDevices: capabilities.data?.canUploadToExistingDeviceGroup ?? false,
    devices, subscriptions, requests, alertLicenses }
}
