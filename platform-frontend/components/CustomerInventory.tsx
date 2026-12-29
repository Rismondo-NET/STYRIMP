import { useState } from "react"
import { Building2 } from "lucide-react"
import { CopyValue, InventoryTable, type Column } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
import { Badge } from "@/components/ui/badge"
import { percent, type Customer as Pricing } from "@/lib/billing"
import { customerCondition, deviceSyncFailed, licenseSyncFailed, matchesCustomer, moduleLabels, orderModes, visibleModules } from "@/lib/customers"
import { formatDateTime } from "@/lib/datetime"
import { statusCategories } from "@/lib/inventory-table"
import type { CustomerListItem as Customer } from "@/types/customers"

type Props = {
  userId: string
  customers: Customer[]
  pricing: Pricing[] | null
  access: Record<string, string[]>
  address: (id: string) => string
  changes: Record<string, "saving" | "failed" | "saved" | "stale">
  toggleBilling: (customer: Customer, key: "costs" | "azure-costs", on: boolean) => void
}

const defaults = { keys: ["customer", "status", "devices", "access"], widths: {}, height: 56 }
const orderingOptions = Object.fromEntries(Object.entries(orderModes).map(([key, mode]) => [key, mode.label]))
const status = (row: Customer) => row.status.charAt(0).toUpperCase() + row.status.slice(1)
const time = (at?: string) => at ? Date.parse(at) : null
function synced(at: string | undefined, on: boolean, failed: boolean) {
  return [formatDateTime(at, "Never"), failed && "Last sync failed", !on && "Auto-sync off"].filter(Boolean).join(" · ")
}

export default function CustomerInventory({ userId, customers, pricing, access, address, changes, toggleBilling }: Props) {
  const [search, setSearch] = useState("")
  const [view, setView] = useState("")
  const [ordering, setOrdering] = useState("")
  const [sync, setSync] = useState("")
  const [moduleKey, setModule] = useState("")
  const prices = new Map(pricing?.map(item => [item.id, item]))
  const all = customers.map(row => ({ ...row, allowedModules: access[row.id] ?? row.allowedModules }))
  const matching = all.filter(row => matchesCustomer(row, search, ordering, sync, moduleKey))
  const { rows, ...category } = statusCategories(all, matching, status, view)
  const open = (row: Customer) => <a className="summary-link" href={address(row.id)}>Open customer</a>
  const columns: Column<Customer>[] = [
    { key: "customer", label: "Customer", width: 330, min: 180, max: 600, text: row => row.name },
    { key: "status", label: "Status", width: 104, min: 90, max: 300, text: status,
      cell: row => <Badge variant={customerCondition(row.status)}>{status(row)}</Badge> },
    { key: "access", label: "Portal access", width: 200, min: 120, max: 460,
      text: row => visibleModules(row.allowedModules).map(key => moduleLabels[key]).join(", ") || "None" },
    { key: "devices", label: "Devices", width: 84, min: 78, max: 220, text: row => String(row.autopilotPartnerCenterDeviceCount),
      sort: row => row.autopilotPartnerCenterDeviceCount },
    { key: "markup", label: "License markup", width: 140, min: 100, max: 300, sort: row => prices.get(row.id)?.effectiveMarkup,
      text: row => {
        const price = prices.get(row.id)
        const fallback = price?.markupPercent === null && price.effectiveMarkup !== null
        return pricing ? percent(price?.effectiveMarkup ?? null) + (fallback ? " · Default" : "") : "Unavailable"
      } },
    { key: "azureMarkup", label: "Azure markup", width: 128, min: 100, max: 300, sort: row => prices.get(row.id)?.effectiveAzureMarkup,
      text: row => pricing ? percent(prices.get(row.id)?.effectiveAzureMarkup ?? null) : "Unavailable" },
    { key: "ordering", label: "Ordering", width: 160, min: 100, max: 300, text: row => orderModes[row.licensesCommerceMode]?.label ?? "Unknown" },
    { key: "deviceSync", label: "Device sync", width: 180, min: 110, max: 360, sort: row => time(row.autopilotPartnerCenterLastSyncedAt),
      text: row => synced(row.autopilotPartnerCenterLastSyncedAt, row.autopilotPartnerCenterSyncEnabled, deviceSyncFailed(row)) },
    { key: "licenseSync", label: "License sync", width: 180, min: 110, max: 360, sort: row => time(row.licensesLastSyncSuccessAt),
      text: row => synced(row.licensesLastSyncSuccessAt, row.licensesSyncEnabled, licenseSyncFailed(row)) },
    { key: "open", label: "Action", width: 130, min: 110, max: 260, sortable: false, text: () => "Open customer", cell: open },
    { key: "tenant", label: "Tenant ID", width: 260, min: 140, max: 460, text: row => row.tenantId },
  ]
  return <InventoryTable noun="customers" label="Customers" storageKey={`styrimp:inventory:customers:${userId}`}
    rows={rows} detailRows={all} columns={columns} defaults={defaults}
    category={{ ...category, label: "Customer status", change: setView }}
    filters={[
      { label: "Ordering", value: ordering, change: setOrdering, options: { "": "All modes", ...orderingOptions } },
      { label: "Sync", value: sync, change: setSync, options: { "": "All sync states", failed: "Last sync failed", off: "Auto-sync off" } },
      { label: "Portal access", value: moduleKey, change: setModule, options: { "": "All modules", ...moduleLabels } },
    ]}
    search={search} placeholder="Search name or tenant ID" onSearch={setSearch}
    clear={() => { setSearch(""); setView(""); setOrdering(""); setSync(""); setModule("") }}
    identity={row => ({ icon: <Building2 size={22} aria-hidden="true" />, secondary: <Match text={row.tenantId} query={search} />,
      copy: row.tenantId })}
    empty={<div className="empty-panel" role="status">No customers match your search. Try another name or tenant ID.</div>}
    details={row => <>
      {columns.slice(1).filter(column => column.key !== "open").map(column => <div key={column.key}><span>{column.label}</span>{column.text(row)}
        {column.key === "tenant" && <CopyValue label="Tenant ID" value={row.tenantId} />}
      </div>)}
      {(["costs", "azure-costs"] as const).map(key => <label className="customers-toggle-row" key={key}>
        {moduleLabels[key]}
        <input type="checkbox" className="customers-switch" role="switch" aria-label={`${moduleLabels[key]} for ${row.name}`}
          disabled={!!changes[row.id] && changes[row.id] !== "saved"} checked={visibleModules(row.allowedModules).includes(key)}
          onChange={event => toggleBilling(row, key, event.target.checked)} />
      </label>)}
      {changes[row.id] === "stale" && <p className="field-error-text" role="alert">Permissions changed for {row.name}. Reload the page to review them before trying again.</p>}
      {changes[row.id] === "failed" && <p className="field-error-text" role="alert">Could not confirm billing access for {row.name}. Reload the page before trying again.</p>}
      {changes[row.id] === "saved" && <p role="status">Billing access saved for {row.name}.</p>}
    </>} actions={row => <a className="ui-button ui-button-default ui-button-size-default" href={address(row.id)}>Open customer</a>} />
}
