import type { buildLinks } from "./navigation.ts"

type Links = ReturnType<typeof buildLinks>
export type SettingKey = "connectionStatus" | "securityChecks" | "customerSignIn" | "flytimp" | "accounting" | "customerPricing" | "priceLists" | "region" | "clientSecrets" | "api" | "notifications" | "backups" | "general" | "certificate" | "updates"
export type Setting = { key: SettingKey; label: string; detail: string }

/** One catalogue for the start page, the tabs inside a setting and the search. */
export const settingGroups: readonly { label: string; items: readonly Setting[] }[] = [
  { label: "Pricing", items: [
    { key: "customerPricing", label: "Markup and customers", detail: "Default markup, overrides and what customers see" },
    { key: "priceLists", label: "Price lists", detail: "Upload the monthly Microsoft price list" },
    { key: "region", label: "Region", detail: "Country and currency for prices" },
  ] },
  { label: "Access", items: [
    { key: "customerSignIn", label: "Customer sign-in", detail: "Entra accounts and access requests" },
    { key: "clientSecrets", label: "App registrations", detail: "Microsoft Entra client secrets, expiry dates and access" },
    { key: "api", label: "API access", detail: "Credentials for other services" },
  ] },
  { label: "Integrations", items: [
    { key: "accounting", label: "Accounting", detail: "Read customer invoices and link customer numbers" },
    { key: "flytimp", label: "FLYTIMP", detail: "Connect customers for software deployment reports" },
  ] },
  { label: "Operations", items: [
    { key: "connectionStatus", label: "Connection status", detail: "Check syncs, deliveries and services across all customers" },
    { key: "notifications", label: "Notifications", detail: "Mail server and who hears about new requests" },
    { key: "backups", label: "Backups", detail: "Daily schedule, retention and manual backups" },
  ] },
  { label: "Platform", items: [
    { key: "securityChecks", label: "Security checks", detail: "Review this installation and customer access" },
    { key: "general", label: "General", detail: "Host name, device changes and background jobs" },
    { key: "certificate", label: "Certificate", detail: "HTTPS certificate of this console" },
    { key: "updates", label: "Platform updates", detail: "Check and install new versions" },
  ] },
]

export function settingLink(links: Links, key: SettingKey) {
  return key === "customerPricing" ? links.markup : links[key]
}

export function settingGroup(key: SettingKey) {
  return settingGroups.find(group => group.items.some(item => item.key === key))!
}

export function filterSettings(query: string) {
  const words = query.toLowerCase().trim().split(/\s+/).filter(Boolean)
  return settingGroups.map(group => ({ ...group, items: group.items.filter(item => {
    const text = `${group.label} ${item.label} ${item.detail}`.toLowerCase()
    return words.every(word => text.includes(word))
  }) })).filter(group => group.items.length)
}
