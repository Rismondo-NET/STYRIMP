import { formatDate, formatDateTime } from "./datetime.ts"
import type { CustomerSummary } from "../types/customers"

const partner = "https://partner.microsoft.com/dashboard/commerce2/customers"
export const externalSteps = [
  ["subscriptions", "Subscriptions and auto-renewal", partner],
  ["azure", "Azure plans, subscriptions, reservations and savings plans", "https://portal.azure.com/#view/Microsoft_Azure_Billing/SubscriptionsBlade"],
  ["gdap", "Delegated admin relationships (GDAP)", "https://partner.microsoft.com/dashboard/commerce2/granularadminaccess/list"],
  ["reseller", "Reseller relationship", partner],
  ["consent", "Customer Portal app and consent in the customer directory", "https://entra.microsoft.com/#view/Microsoft_AAD_IAM/StartboardApplicationsMenuBlade/~/AppAppsPreview"],
  ["guests", "Former guest accounts in the partner directory", "https://entra.microsoft.com/#view/Microsoft_AAD_UsersAndTenants/UserManagementMenuBlade/~/AllUsers"],
] as const
export type Step = typeof externalSteps[number][0]
export type Confirmation = { step: Step; confirmed: boolean; revision: string; at: string; by: string | null }
type Connections = { dedicated: number; shared: number }
export type EndServiceReport = {
  checkedAt: string
  customer: Pick<CustomerSummary, "id" | "status" | "licensesSyncEnabled" | "autopilotPartnerCenterSyncEnabled" |
    "licensesCommerceMode" | "licensesLastSyncSuccessAt" | "licensesLastSyncStatus" | "allowedModules"> &
    { portalSignInEnabled: boolean; accessHold: boolean; accountingLinked: boolean }
  requests: { waiting: number; approved: number; other: number } | null
  changes: number | null
  quotations: number | null
  operations: { running: number; unknown: number } | null
  devices: { syncedAt?: string | null; failedAt?: string | null } | null
  subscriptions: { current: boolean; uncertain: number; active: { name: string; commitmentEndAt: string | null }[] } | null
  azureCostMonths: number | null
  invoices: number | null
  people: { approved: number; pending: number } | null
  webhooks: Connections | null
  credentials: Connections | null
  flytimp: boolean | null
  confirmations: Confirmation[] | null
}

export function syncAge(checked: string, synced?: string | null, failed = false) {
  if (!synced) return failed ? "Unknown · Sync failed" : "Unknown · Never synced"
  const hours = (Date.parse(checked) - Date.parse(synced)) / 3_600_000
  if (!(hours >= 0)) return "Unknown · Check sync time"
  const age = hours < 1 ? "Under 1 hour ago" : hours < 2 ? "1 hour ago" : Math.floor(hours) + " hours ago"
  return (failed ? "Unknown · Last attempt failed · " : hours > 48 ? "Unknown · " : "") + age + " · " + formatDateTime(synced)
}

export function termEnd(value: string | null) {
  // The term ends on the stated UTC day, even when the last second falls on tomorrow in Vienna.
  return value?.startsWith("9999-") ? "No end date" : formatDate(value?.slice(0, 10), "Unknown end date")
}

export function openWork({ requests, changes, quotations, operations }: EndServiceReport) {
  return (requests ? requests.waiting + requests.approved + requests.other : 0) +
    (changes ?? 0) + (quotations ?? 0) + (operations ? operations.running + operations.unknown : 0) > 0
}

export function requestExport(id: string) {
  return `/api/v1/admin/customers/${encodeURIComponent(id)}/licenses/actions/export?status=all&columns=request,status,quantity,creator,created,updated,renewalDate`
}
