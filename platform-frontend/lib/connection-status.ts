import { buildConsoleLinks } from "./navigation.ts"

export const statusPath = "/api/v1/admin/connection-status"

export const destinations = {
  general: "General", customers: "Customers", usage: "Azure sync", invoices: "Microsoft invoices",
  accounting: "Accounting", flytimp: "FLYTIMP", notifications: "Notifications", webhooks: "Webhooks",
  backups: "Backups", certificate: "Certificate", clientSecrets: "App registrations",
}

export type Connection = {
  name: string
  destination: keyof typeof destinations
  status: {
    state: "Working" | "Needs attention" | "Waiting" | "Off" | "Not verified"
    reason: string
    nextStep: string
    lastSuccessAt: string | null
    expiresAt?: string | null
    total?: number | null
    affectedCount?: number | null
    affected?: { name: string; reason: string }[] | null
  }
}

export type ConnectionReport = { readAt: string; rows: Connection[] }

export function connectionLinks(customerId: string | null, preview: boolean) {
  const links = buildConsoleLinks({ variant: "admin", roles: ["Partner.Admin"], customerId, preview })
  const billing = links.billing + (links.billing.includes("?") ? "&" : "?") + "tab="
  return { ...links, usage: billing + "usage", invoices: billing + "invoices", webhooks: links.notifications + "#webhooks" }
}

export function connectionRows(report: ConnectionReport | null) {
  return report?.rows.map(row => ({ ...row, id: row.name })) ?? null
}

export function stateVariant(state: Connection["status"]["state"]) {
  return state === "Working" ? "success" : state === "Needs attention" ? "destructive" : state === "Waiting" ? "pending" : "neutral"
}
