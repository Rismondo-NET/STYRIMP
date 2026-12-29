import { matchesCustomer, moduleLabels, visibleModules } from "../../lib/customers.ts"
import { sortRows, statusCategories } from "../../lib/inventory-table.ts"
import type { CustomerListItem } from "../../types/customers"
import type { Customer } from "../../lib/billing"

export function customerPage(customers: CustomerListItem[], pricing: Customer[], query: URLSearchParams) {
  const get = (key: string) => query.get(key) ?? ""
  const matching = customers.filter(item => matchesCustomer(item, get("search"), get("ordering"), get("sync"), get("module")))
  const { counts, rows } = statusCategories(customers, matching, row => row.status, get("status"))
  const priced = rows.map(row => {
    const price = pricing.find(item => item.id === row.id) ?? pricing[0]
    return { ...row, markupPercent: price.markupPercent, effectiveMarkup: price.effectiveMarkup, effectiveAzureMarkup: price.effectiveAzureMarkup }
  })
  const ordered = sortRows(priced, row => {
    switch (get("sort")) {
      case "tenant": return row.tenantId
      case "status": return row.status
      case "access": return visibleModules(row.allowedModules).map(key => moduleLabels[key]).join(", ") || "None"
      case "devices": return row.autopilotPartnerCenterDeviceCount
      case "markup": return row.effectiveMarkup
      case "azureMarkup": return row.effectiveAzureMarkup
      case "ordering": return row.licensesCommerceMode
      case "deviceSync": return row.autopilotPartnerCenterLastSyncedAt
      case "licenseSync": return row.licensesLastSyncSuccessAt
      default: return row.name
    }
  }, get("direction") === "desc")
  const start = Number(get("cursor"))
  return Response.json({ items: ordered.slice(start, start + 50), total: rows.length, counts, customerCount: customers.length,
    nextCursor: start + 50 < rows.length ? String(start + 50) : null })
}
