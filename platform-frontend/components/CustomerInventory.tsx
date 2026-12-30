import { DrawerAccess } from "./access/CustomerAccess"
import { useState } from "react"
import { OverlayGuard } from "@/components/ui/overlay-guard"
import { Building2 } from "lucide-react"
import { CopyValue, InventoryTable, type Column, type InventorySort } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
import { Badge } from "@/components/ui/badge"
import { percent } from "@/lib/billing"
import { customerCondition, deviceSyncFailed, licenseSyncFailed, moduleLabels, orderModes, visibleModules } from "@/lib/customers"
import { formatDateTime } from "@/lib/datetime"
import { useServerPages, type ServerPage } from "./inventory/useServerPages"
import type { CustomerSummary } from "@/types/customers"

export type Customer = Omit<CustomerSummary, "autopilotPartnerCenterSyncEligibleDeviceCount"> & {
  markupPercent: number | null
  effectiveMarkup: number | null
  effectiveAzureMarkup: number | null
}
type Page = ServerPage<Customer> & { customerCount: number }

type Props = {
  request: typeof fetch
  userId: string
  list: ReturnType<typeof useCustomerPages>
  access: Record<string, string[]>
  address: (id: string) => string
  changes: Record<string, "saving" | "failed" | "saved" | "stale">
  toggleBilling: (customer: Customer, key: "costs" | "azure-costs" | "invoices", on: boolean) => void
}

const defaults = { keys: ["customer", "status", "devices", "access"], widths: {}, height: 56 }
const orderingOptions = Object.fromEntries(Object.entries(orderModes).map(([key, mode]) => [key, mode.label]))
const status = (row: Customer) => row.status.charAt(0).toUpperCase() + row.status.slice(1)
const time = (at?: string) => at ? Date.parse(at) : null
function synced(at: string | undefined, on: boolean, failed: boolean) {
  return [formatDateTime(at, "Never"), failed && "Last sync failed", !on && "Auto-sync off"].filter(Boolean).join(" · ")
}

const initialSort = { key: "customer", descending: false }

export function useCustomerPages(request: typeof fetch) {
  const [search, setSearch] = useState("")
  const [view, setView] = useState("")
  const [ordering, setOrdering] = useState("")
  const [sync, setSync] = useState("")
  const [moduleKey, setModule] = useState("")
  const [sort, setSort] = useState<InventorySort>(initialSort)
  const query = new URLSearchParams({ search, status: view, ordering, sync, module: moduleKey, sort: sort.key,
    direction: sort.descending ? "desc" : "asc" })
  const server = useServerPages<Customer, Page>("/api/v1/admin/customers/page", query.toString(), request)
  const [last, setLast] = useState<Page>()
  if (server.denied && last) setLast(undefined)
  if (server.page && server.page !== last) setLast(server.page)
  return { search, setSearch, view, setView, ordering, setOrdering, sync, setSync, moduleKey, setModule,
    sort, setSort, server, customerCount: last?.customerCount, counts: last?.counts ?? {} }
}

export default function CustomerInventory({ request, userId, list, access, address, changes, toggleBilling }: Props) {
  const { search, setSearch, view, setView, ordering, setOrdering, sync, setSync, moduleKey, setModule, sort, setSort, server, counts } = list
  const options = Object.fromEntries(Object.keys(counts).filter(Boolean).map(key => [key, key.charAt(0).toUpperCase() + key.slice(1)]))
  const open = (row: Customer) => <a className="summary-link" href={address(row.id)} aria-label={`Open customer ${row.name}`}>Open customer</a>
  const columns: Column<Customer>[] = [
    { key: "customer", label: "Customer", width: 330, min: 180, max: 600, text: row => row.name },
    { key: "status", label: "Status", width: 104, min: 90, max: 300, text: status,
      cell: row => <Badge variant={customerCondition(row.status)}>{status(row)}</Badge> },
    { key: "access", label: "Portal access", width: 200, min: 120, max: 460,
      text: row => visibleModules(row.allowedModules).map(key => moduleLabels[key]).join(", ") || "None" },
    { key: "devices", label: "Devices", width: 84, min: 78, max: 220, text: row => String(row.autopilotPartnerCenterDeviceCount),
      sort: row => row.autopilotPartnerCenterDeviceCount },
    { key: "markup", label: "License markup", width: 140, min: 100, max: 300, text: row =>
      percent(row.effectiveMarkup) + (row.markupPercent === null && row.effectiveMarkup !== null ? " · Default" : "") },
    { key: "azureMarkup", label: "Azure markup", width: 128, min: 100, max: 300, text: row => percent(row.effectiveAzureMarkup) },
    { key: "ordering", label: "Ordering", width: 160, min: 100, max: 300, text: row => orderModes[row.licensesCommerceMode]?.label ?? "Unknown" },
    { key: "deviceSync", label: "Device sync", width: 180, min: 110, max: 360, sort: row => time(row.autopilotPartnerCenterLastSyncedAt),
      text: row => synced(row.autopilotPartnerCenterLastSyncedAt, row.autopilotPartnerCenterSyncEnabled, deviceSyncFailed(row)) },
    { key: "licenseSync", label: "License sync", width: 180, min: 110, max: 360, sort: row => time(row.licensesLastSyncSuccessAt),
      text: row => synced(row.licensesLastSyncSuccessAt, row.licensesSyncEnabled, licenseSyncFailed(row)) },
    { key: "open", label: "Action", width: 130, min: 110, max: 260, sortable: false, text: () => "Open customer", cell: open },
    { key: "tenant", label: "Tenant ID", width: 260, min: 140, max: 460, text: row => row.tenantId },
  ]
  return <InventoryTable noun="customers" label="Customers" storageKey={`styrimp:inventory:customers:${userId}`}
    rows={server.page?.items ?? []} retainDetail={!server.denied} total={server.page?.total ?? 0}
    server={{ ...server, nextCursor: server.page?.nextCursor ?? null }}
    order={{ sort, change: next => setSort(next ?? initialSort) }} columns={columns} defaults={defaults}
    category={{ initial: "", value: view, counts, options: { "": "All", ...options }, label: "Customer status", change: setView }}
    filters={[
      { label: "Ordering", value: ordering, change: setOrdering, options: { "": "All modes", ...orderingOptions } },
      { label: "Sync", value: sync, change: setSync, options: { "": "All sync states", failed: "Last sync failed", off: "Auto-sync off" } },
      { label: "Portal access", value: moduleKey, change: setModule, options: { "": "All modules", ...moduleLabels } },
    ]}
    search={search} placeholder="Search name or tenant ID" onSearch={value => setSearch(value.slice(0, 256))}
    clear={() => { setSearch(""); setView(""); setOrdering(""); setSync(""); setModule("") }}
    identity={row => ({ icon: <Building2 size={22} aria-hidden="true" />, secondary: <Match text={row.tenantId} query={search} />,
      copy: row.tenantId })}
    empty={<div className="empty-panel" role="status">No customers match your search. Try another name or tenant ID.</div>}
    details={original => {
      const row = { ...original, allowedModules: access[original.id] ?? original.allowedModules }
      // Billing access saves with each switch, so there is nothing to lose once the save has finished.
      return <>
      <OverlayGuard busy={changes[row.id] === "saving"} dirty={false} />
      <DrawerAccess id={row.id} request={request} />
      {columns.slice(1).filter(column => column.key !== "open").map(column => <div key={column.key}><span>{column.label}</span>{column.text(row)}
        {column.key === "tenant" && <CopyValue label="Tenant ID" value={row.tenantId} />}
      </div>)}
      {(["costs", "azure-costs", "invoices"] as const).map(key => <label className="customers-toggle-row" key={key}>
        {moduleLabels[key]}
        <input type="checkbox" className="customers-switch" role="switch" aria-label={`${moduleLabels[key]} for ${row.name}`}
          disabled={!!changes[row.id] && changes[row.id] !== "saved"} checked={visibleModules(row.allowedModules).includes(key)}
          onChange={event => toggleBilling(row, key, event.target.checked)} />
      </label>)}
      {changes[row.id] === "stale" && <p className="field-error-text" role="alert">Permissions changed for {row.name}. Reload the page to review them before trying again.</p>}
      {changes[row.id] === "failed" && <p className="field-error-text" role="alert">Could not confirm billing access for {row.name}. Reload the page before trying again.</p>}
      {changes[row.id] === "saved" && <p role="status">Billing access saved for {row.name}.</p>}
    </> }} actions={row => <a className="ui-button ui-button-default ui-button-size-default" href={address(row.id)}>Open customer</a>} />
}
