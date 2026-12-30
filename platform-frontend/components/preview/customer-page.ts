import { matchesCustomer, moduleLabels, visibleModules } from "../../lib/customers.ts"
import { sortRows, statusCategories } from "../../lib/inventory-table.ts"
import type { CustomerListItem } from "../../types/customers"
import { escapeExportCsvCell } from "../../lib/csv-export.ts"
import type { Customer } from "../../lib/billing"

function customerRows(customers: CustomerListItem[], pricing: Customer[], query: URLSearchParams) {
  const get = (key: string) => query.get(key) ?? ""
  const tags = get("tags") ? JSON.parse(get("tags")) as string[] : []
  const matching = customers.filter(item => matchesCustomer(item, get("search"), get("ordering"), get("sync"), get("module"), tags, get("untagged") === "true"))
  const { counts, rows } = statusCategories(customers, matching, row => row.status, get("status"))
  const priced = rows.map(row => {
    const price = pricing.find(item => item.id === row.id) ?? pricing[0]
    return { ...row, tags: row.tags ?? [], markupPercent: price.markupPercent, effectiveMarkup: price.effectiveMarkup, effectiveAzureMarkup: price.effectiveAzureMarkup }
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
  return { ordered, counts, total: rows.length, get }
}

export function customerPage(customers: CustomerListItem[], pricing: Customer[], query: URLSearchParams) {
  const { ordered, counts, total, get } = customerRows(customers, pricing, query)
  const start = Number(get("cursor"))
  return Response.json({ items: ordered.slice(start, start + 50), total, counts, customerCount: customers.length,
    nextCursor: start + 50 < total ? String(start + 50) : null })
}

const exportLabels: Record<string, string> = { customer: "Customer", status: "Status", access: "Portal access", devices: "Devices", markup: "License markup",
  azureMarkup: "Azure markup", ordering: "Ordering", deviceSync: "Device sync", licenseSync: "License sync", tenant: "Tenant ID", tags: "Tags" }

/** The same rows as the page, all of them, with the chosen columns. Tags are joined with a semicolon and guarded like every text cell. */
export function customerExport(customers: CustomerListItem[], pricing: Customer[], query: URLSearchParams) {
  const keys = (query.get("columns") ?? "").split(",")
  if (keys[0] !== "customer" || keys.some(key => !exportLabels[key])) return Response.json({ message: "Check the customer filters and export columns, then try again." }, { status: 400 })
  const { ordered } = customerRows(customers, pricing, query)
  const cell = (row: (typeof ordered)[number], key: string) => ({
    customer: row.name, status: row.status, access: visibleModules(row.allowedModules).map(module => moduleLabels[module]).join(", "),
    devices: String(row.autopilotPartnerCenterDeviceCount), markup: String(row.effectiveMarkup ?? ""), azureMarkup: String(row.effectiveAzureMarkup ?? ""),
    ordering: row.licensesCommerceMode, deviceSync: row.autopilotPartnerCenterLastSyncedAt ?? "", licenseSync: row.licensesLastSyncSuccessAt ?? "",
    tenant: row.tenantId, tags: row.tags.join("; "),
  } as Record<string, string>)[key]
  const lines = [keys.map(key => escapeExportCsvCell(exportLabels[key])), ...ordered.map(row => keys.map(key => escapeExportCsvCell(cell(row, key))))]
  return new Response(lines.map(line => line.join(",")).join("\n"), { headers: { "content-type": "text/csv; charset=utf-8" } })
}
