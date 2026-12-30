"use client"

import { useState } from "react"
import { ArrowLeft, UserRound } from "lucide-react"
import { CopyValue, InventoryTable, type Column, type InventorySort } from "@/components/inventory/InventoryTable"
import { useServerPages, type ServerPage } from "@/components/inventory/useServerPages"
import { Badge } from "@/components/ui/badge"
import { formatDateTime } from "@/lib/datetime"
import { buildLinks } from "@/lib/navigation"
import { nextStep, signInPath, type GuestRow } from "@/lib/access-requests"
import { ReadProblem, useSettings } from "./CustomerSignIn"
import styles from "./Access.module.css"

const defaults = { keys: ["displayName", "customer", "state", "next"], widths: {}, height: 56 }
const initial = { key: "displayName", descending: false }
const status = (g: GuestRow) => g.suspendedAt ? "Suspended" : "Previously active"
const columns: Column<GuestRow>[] = [
  { key: "displayName", label: "Former guest", width: 280, min: 165, max: 600, text: g => g.displayName || g.email || g.entraOid },
  { key: "customer", label: "Customer", width: 210, min: 125, max: 500, text: g => g.customer },
  { key: "state", label: "Previous status", width: 145, min: 120, max: 250, text: status,
    cell: g => <Badge variant="neutral">{status(g)}</Badge> },
  { key: "email", label: "Email", width: 240, min: 150, max: 500, text: g => g.email },
  { key: "entraOid", label: "Object ID", width: 340, min: 150, max: 560, text: g => g.entraOid },
]

type Props = { userId: string; customerId?: string; unavailable?: boolean; preview?: boolean; request?: typeof fetch }

export default function FormerGuests({ userId, customerId, unavailable, preview, request = fetch }: Props) {
  const links = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview })
  const settings = useSettings(request)
  const [customer, setCustomer] = useState(customerId ?? "")
  const [state, setState] = useState("all")
  const [search, setSearch] = useState("")
  const [sort, setSort] = useState<InventorySort>(initial)
  const params = new URLSearchParams({ state, sort: sort.key, direction: sort.descending ? "desc" : "asc" })
  if (customer) params.set("customerId", customer)
  if (search.trim()) params.set("search", search.trim())
  const list = useServerPages<GuestRow, ServerPage<GuestRow>>(signInPath + "/guests", params.toString(), request,
    { enabled: !unavailable && !!settings.data })
  const clear = () => { setCustomer(""); setState("all"); setSearch("") }
  const step = (record: GuestRow) => settings.data ? nextStep(record, settings.data) : ""
  const table: Column<GuestRow>[] = [...columns, { key: "next", label: "Next step", width: 340, min: 180, max: 540,
    text: step, sortable: false }]
  return <div className={`portal-page-stack ${styles.page}`}>
    <a className={`summary-link ${styles.back}`} href={links.customerSignIn}><ArrowLeft size={16} /> Customer sign-in</a>
    <header className="autopilot-page-header"><div><h1 className="page-heading">Former guest accounts</h1>
      <p className="autopilot-stats">These records have no access. Check each person separately. Names and email addresses do not prove identity.</p></div></header>
    {unavailable ? <p role="alert">This customer is unavailable. <a className="summary-link" href={links.guests}>View all guests</a></p>
      : settings.error ? <ReadProblem error={settings.error} retry={settings.refetch} /> : !settings.data ? <p role="status">Loading customer access…</p> :
      <InventoryTable noun="guests" label="Former guest accounts" storageKey={`styrimp:inventory:guests:${userId}`}
        selectable={false} rows={list.page?.items ?? []} total={list.page?.total} columns={table} defaults={defaults}
        server={{ ...list, nextCursor: list.page?.nextCursor ?? null }} order={{ sort, change: value => setSort(value ?? initial) }}
        category={{ label: "Previous status", options: { all: "All", active: "Previously active", suspended: "Suspended" },
          value: state, initial: "all", change: setState, counts: list.page?.counts ?? {} }}
        filters={[{ label: "Customer", value: customer, change: setCustomer, options: { "": "All customers",
          ...Object.fromEntries(settings.data.customers.map(c => [c.id, c.name])) } }]}
        search={search} placeholder="Search guests or customers" onSearch={value => setSearch(value.slice(0, 256))} clear={clear}
        identity={g => ({ icon: <UserRound size={20} />, secondary: g.email || "No email supplied" })}
        empty={search || customer || state !== "all" ? <p>No matching guests. <button className="summary-link" onClick={clear}>Clear filters</button></p>
          : <p>There are no former guest accounts to review.</p>}
        details={g => <section className={styles.review}>
          {list.failure && <p role="alert">Could not refresh the guest list. Close this panel and retry the page.</p>}
          <dl>
            <div><dt>Email</dt><dd>{g.email || "No email supplied"}</dd></div>
            <div><dt>Object ID</dt><dd>{g.entraOid}<CopyValue label="object ID" value={g.entraOid} /></dd></div>
            <div><dt>Customer</dt><dd>{g.customer} · {g.customerStatus === "active" ? "Active" : "Suspended"}{g.paused && " · Paused"}</dd></div>
            <div><dt>Previous status</dt><dd>{g.suspendedAt ? "Suspended since " + formatDateTime(g.suspendedAt) + " (Vienna)" : "Previously active"}</dd></div>
            <div><dt>Next step</dt><dd>{step(g)}</dd></div>
          </dl>
          <a className="summary-link" href={buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview, customerId: g.customerId }).accessRequests}>Review access requests</a>
        </section>} />}
  </div>
}
