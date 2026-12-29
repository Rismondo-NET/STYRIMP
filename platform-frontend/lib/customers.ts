import type { CustomerSummary } from "../types/customers"

/** What a customer's users can open. The keys are the module names of the API. */
export const moduleLabels = {
  autopilot: "Devices",
  licenses: "Licenses",
  azure: "Azure",
  costs: "License billing",
  "azure-costs": "Azure billing",
  prices: "Store prices",
}
export type ModuleKey = keyof typeof moduleLabels
export const moduleKeys = Object.keys(moduleLabels) as ModuleKey[]

export const visibleModules = (modules: readonly string[] = []) =>
  moduleKeys.filter((key) => modules.some((entry) => entry.toLowerCase() === key))

/** The list to store after one switch. It leaves out names of older versions, which the API no longer accepts. */
export const switchModule = (modules: readonly string[], key: ModuleKey, on: boolean) => {
  const permitted = visibleModules(modules)
  return moduleKeys.filter((entry) => entry === key ? on : permitted.includes(entry))
}

export const orderModes: Record<string, { label: string; detail: string }> = {
  view_only: { label: "View only", detail: "The customer sees licenses but cannot request changes." },
  approval_required: { label: "Approval required", detail: "Each request waits until a partner administrator approves it." },
  self_service: { label: "Self-service", detail: "Requests need no approval. A partner administrator still places the order in Partner Center." },
}

export const customerCondition = (status: string) => {
  const value = status.toLowerCase()
  return value === "active" ? "success" as const : value === "suspended" ? "destructive" as const : "neutral" as const
}

export function deviceSyncFailed({ autopilotPartnerCenterLastFailedAt: failed, autopilotPartnerCenterLastSyncedAt: synced }: CustomerSummary) {
  return Boolean(failed && (!synced || Date.parse(failed) > Date.parse(synced)))
}

export const licenseSyncFailed = ({ licensesLastSyncStatus }: CustomerSummary) =>
  ["failed", "error"].includes(licensesLastSyncStatus?.trim().toLowerCase() ?? "")
