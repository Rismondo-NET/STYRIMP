"use client"

import { useQuery } from "@tanstack/react-query"
import { Building2 } from "lucide-react"
import { useState } from "react"
import { CopyValue, InventoryTable, type Column } from "@/components/inventory/InventoryTable"
import { Button } from "@/components/ui/button"
import { Match } from "@/components/ui/search"
import { Skeleton } from "@/components/ui/skeleton"
import { formatDateTime } from "@/lib/datetime"
import { buildLinks } from "@/lib/navigation"
import { discoveryView, relationshipsOf, type DiscoveredCustomer } from "@/lib/partner-center-customers"
import { ADMIN_PREFIX } from "@/lib/navigation"

type Snapshot = { readAt: string; items: DiscoveredCustomer[] }
type Props = { userId: string; preview?: boolean; request?: typeof fetch }
const defaults = { keys: ["customer", "status", "relationship", "duplicate", "open"], widths: {}, height: 56 }
const guidance = "To add a customer, copy the tenant ID and add it under Customers."
// Microsoft returns "reseller" or "microsoft_support".
const words = (value: string) => value.charAt(0).toUpperCase() + value.slice(1).replaceAll("_", " ")

export default function PartnerCenterCustomers({ userId, preview, request = fetch }: Props) {
  const [search, setSearch] = useState("")
  const [view, setView] = useState("")
  const [status, setStatus] = useState("")
  const [relationship, setRelationship] = useState("")
  const { data, isError, isFetching, error, refetch } = useQuery({
    queryKey: ["partner-center-customers", userId, preview], retry: false, gcTime: 0,
    queryFn: async ({ signal }): Promise<Snapshot> => {
      const response = await request("/api/v1/admin/customers/partner-center", { cache: "no-store", signal })
        .catch(() => { throw new Error("Could not reach STYRIMP. Check your connection and try again.") })
      const result = await response.json().catch(() => null)
      if (!response.ok || !Array.isArray(result?.items)) throw new Error(result?.message || "Could not load Partner Center customers. Try again later.")
      return result
    },
  })
  const items = data?.items ?? []
  const { rows, counts } = discoveryView(items, search, view, status, relationship)
  const relationships = Object.fromEntries(items.flatMap(relationshipsOf).map(value => [value, words(value)]))
  const open = (row: DiscoveredCustomer) => row.customerId
    ? <a className="summary-link" href={buildLinks({ variant: "admin", roles: [], customerId: row.customerId, preview }).customer}>Open customer</a>
    : "—"
  const columns: Column<DiscoveredCustomer>[] = [
    { key: "customer", label: "Customer", width: 280, min: 180, max: 600, text: row => row.name || row.tenantId },
    { key: "status", label: "STYRIMP", width: 150, min: 100, max: 300,
      text: row => row.status ? words(row.status) : "Not in STYRIMP" },
    { key: "relationship", label: "Relationship", width: 140, min: 110, max: 300, text: row => row.relationship && words(row.relationship) },
    { key: "duplicate", label: "Possible duplicate", width: 180, min: 130, max: 360, text: row => row.duplicateReason },
    { key: "open", label: "Action", width: 130, min: 110, max: 260, sortable: false, text: () => "", cell: open },
    { key: "tenant", label: "Tenant ID", width: 290, min: 140, max: 460, text: row => row.tenantId },
    { key: "domain", label: "Domain", width: 210, min: 130, max: 460, text: row => row.domain },
  ]
  return <div className="portal-page-stack customers-page">
    <header className="autopilot-page-header">
      <div><h1 className="page-heading">Partner Center customers</h1>
        {data && !isError && <p className="autopilot-stats">Read {formatDateTime(data.readAt)}. {guidance}</p>}
      </div>
      <a className="ui-button ui-button-outline ui-button-size-default" href={preview ? "/preview/customers" : `${ADMIN_PREFIX}/customers`}>Back to Customers</a>
    </header>
    {isError ? <div className="notice-banner notice-banner-error" role="alert">
      <p>{error.message}</p>
      <Button variant="outline" disabled={isFetching} onClick={() => refetch()}>{isFetching ? "Loading customers..." : "Try again"}</Button>
    </div> : !data ? <div className="table-skeleton" role="status" aria-label="Loading Partner Center customers">
      {[1, 2, 3, 4].map(key => <Skeleton className="table-skeleton-row" key={key} />)}
    </div> : !items.length ? <div className="empty-panel" role="status">Partner Center returned no customers. Check your customer relationships in Partner Center.</div>
      : <InventoryTable noun="customers" label="Partner Center customers" selectable={false}
        storageKey={`styrimp:inventory:partner-center-customers:${userId}`} rows={rows} columns={columns} defaults={defaults}
        category={{ label: "Customer registration", value: view, change: setView, initial: "", counts,
          options: { "": "All", local: "In STYRIMP", other: "Not in STYRIMP", duplicates: "Possible duplicates" } }}
        filters={[
          { label: "STYRIMP status", value: status, change: setStatus, options: { "": "All statuses", active: "Active", suspended: "Suspended" } },
          { label: "Relationship", value: relationship, change: setRelationship, options: { "": "All relationships", ...relationships } },
        ]}
        search={search} placeholder="Name, domain or tenant ID" onSearch={setSearch}
        clear={() => { setSearch(""); setView(""); setStatus(""); setRelationship("") }}
        identity={row => ({ icon: <Building2 size={22} aria-hidden="true" />, secondary: <Match text={row.domain || (row.name ? row.tenantId : "")} query={search} /> })}
        empty={<div className="empty-panel" role="status">No customers match. Change your search or clear the filters.</div>}
        details={row => <>
          {columns.slice(1).filter(column => column.key !== "open").map(column => <div key={column.key}><span>{column.label}</span>{column.text(row) || "—"}
            {column.key === "tenant" && <CopyValue label="Tenant ID" value={row.tenantId} />}
            {column.key === "domain" && row.domain && <CopyValue label="Domain" value={row.domain} />}
          </div>)}
          {!row.customerId && <p>{guidance}</p>}
        </>} actions={row => row.customerId && open(row)} />}
  </div>
}
