"use client"

import { useRef, useState } from "react"
import { ArrowLeft, UserRound } from "lucide-react"
import { CopyValue, InventoryTable, type Column, type InventorySort } from "@/components/inventory/InventoryTable"
import { useServerPages, type ServerPage } from "@/components/inventory/useServerPages"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { Badge } from "@/components/ui/badge"
import { formatDateTime } from "@/lib/datetime"
import { buildLinks } from "@/lib/navigation"
import { guestChange, post, signInPath, type GuestRow } from "@/lib/access-requests"
import { ReadProblem, useSettings } from "./CustomerSignIn"
import styles from "./Access.module.css"

const defaults = { keys: ["displayName", "customer", "state"], widths: {}, height: 56 }
const initial = { key: "displayName", descending: false }
const status = (g: GuestRow) => g.suspendedAt ? "Suspended" : "Active"
const columns: Column<GuestRow>[] = [
  { key: "displayName", label: "Guest", width: 280, min: 165, max: 600, text: g => g.displayName || g.email || g.entraOid },
  { key: "customer", label: "Customer", width: 210, min: 125, max: 500, text: g => g.customer },
  { key: "state", label: "Guest status", width: 145, min: 120, max: 250, text: status,
    cell: g => <Badge variant={g.suspendedAt ? "neutral" : "success"}>{status(g)}</Badge> },
  { key: "email", label: "Email", width: 240, min: 150, max: 500, text: g => g.email },
  { key: "entraOid", label: "Object ID", width: 340, min: 150, max: 560, text: g => g.entraOid },
]

type Props = { userId: string; customerId?: string; unavailable?: boolean; preview?: boolean; request?: typeof fetch }

export default function Guests({ userId, customerId, unavailable, preview, request = fetch }: Props) {
  const links = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview })
  const settings = useSettings(request)
  const [customer, setCustomer] = useState(customerId ?? "")
  const [state, setState] = useState("all")
  const [search, setSearch] = useState("")
  const [sort, setSort] = useState<InventorySort>(initial)
  const [selected, select] = useState<GuestRow>()
  const [busy, setBusy] = useState(false)
  const saving = useRef(false)
  const [notice, setNotice] = useState<{ id: string; text: string; failed: boolean }>()
  const params = new URLSearchParams({ state, sort: sort.key, direction: sort.descending ? "desc" : "asc" })
  if (customer) params.set("customerId", customer)
  if (search.trim()) params.set("search", search.trim())
  const list = useServerPages<GuestRow, ServerPage<GuestRow>>(signInPath + "/guests", params.toString(), request,
    { enabled: !unavailable && !!settings.data })
  if (list.denied && selected) select(undefined)
  const clear = () => { setCustomer(""); setState("all"); setSearch("") }
  async function save(guest: GuestRow) {
    const body = guestChange(guest)
    if (!body || saving.current) return
    saving.current = true
    setBusy(true)
    const failure = "Could not confirm the change. Reload the guest list and check access before trying again."
    try {
      const result = await post(request, signInPath + "/" + guest.customerId + "/guests/" + guest.id, body)
      const text = result.ok ? (body.suspended ? "Guest suspended." : "Guest reinstated.")
        : result.status === 409 ? "Guest access changed. Check the current guest and customer status before trying again."
        : result.status === 403 ? "Access denied. Sign in again as a partner administrator." : failure
      setNotice({ id: guest.id, text, failed: !result.ok })
      if (result.ok || result.status === 409) await list.refresh()
    } catch {
      setNotice({ id: guest.id, text: failure, failed: true })
    } finally {
      saving.current = false
      setBusy(false)
      select(undefined)
    }
  }
  const feedback = notice && <p role={notice.failed ? "alert" : "status"}
    className={notice.failed ? "notice-banner notice-banner-error" : "notice-banner notice-banner-info"}>{notice.text}</p>
  return <div className={`portal-page-stack ${styles.page}`}>
    <a className={`summary-link ${styles.back}`} href={links.customerSignIn}><ArrowLeft size={16} /> Customer sign-in</a>
    <header className="autopilot-page-header"><div><h1 className="page-heading">Guests</h1>
      <p className="autopilot-stats">Guest status applies to STYRIMP only. The customer’s status, roles and modules still apply.</p></div></header>
    {feedback}
    {unavailable ? <p role="alert">This customer is unavailable. <a className="summary-link" href={links.guests}>View all guests</a></p>
      : settings.error ? <ReadProblem error={settings.error} retry={settings.refetch} /> : !settings.data ? <p role="status">Loading customer access…</p> :
      <InventoryTable noun="guests" label="Guests" storageKey={`styrimp:inventory:guests:${userId}`}
        selectable={false} rows={list.page?.items ?? []} total={list.page?.total} columns={columns} defaults={defaults}
        server={{ ...list, nextCursor: list.page?.nextCursor ?? null }} order={{ sort, change: value => setSort(value ?? initial) }}
        category={{ label: "Guest status", options: { all: "All", active: "Active", suspended: "Suspended" },
          value: state, initial: "all", change: setState, counts: list.page?.counts ?? {} }}
        filters={[{ label: "Customer", value: customer, change: setCustomer, options: { "": "All customers",
          ...Object.fromEntries(settings.data.customers.map(c => [c.id, c.name])) } }]}
        search={search} placeholder="Search guests or customers" onSearch={value => setSearch(value.slice(0, 256))} clear={clear}
        identity={g => ({ icon: <UserRound size={20} />, secondary: g.email || "No email supplied" })}
        empty={search || customer || state !== "all" ? <p>No matching guests. <button className="summary-link" onClick={clear}>Clear filters</button></p>
          : <p>No guests yet. Guests appear here after their first sign-in through your directory.</p>}
        detailBusy={!!selected}
        details={g => <section className={styles.review}>
          {notice?.id === g.id && feedback}
          {list.failure && <p role="alert">Could not refresh the guest list. Close this panel and retry the page.</p>}
          <dl>
            <div><dt>Email</dt><dd>{g.email || "No email supplied"}</dd></div>
            <div><dt>Object ID</dt><dd>{g.entraOid}<CopyValue label="object ID" value={g.entraOid} /></dd></div>
            <div><dt>Customer</dt><dd>{g.customer} · {g.customerStatus === "active" ? "Active" : "Suspended"}{g.paused && " · Paused"}</dd></div>
            <div><dt>Guest status</dt><dd>{g.suspendedAt ? "Suspended since " + formatDateTime(g.suspendedAt) + " (Vienna)" : "Active"}</dd></div>
          </dl>
          <p>Suspending a guest here does not end access to other resources in your Entra directory.</p>
          {!guestChange(g) && <p>Restore customer access before reinstating this guest.</p>}
        </section>}
        actions={g => <>
          <Button variant={g.suspendedAt ? "default" : "destructive"} disabled={!guestChange(g) || busy || !!list.failure}
            onClick={() => select(g)}>{g.suspendedAt ? "Reinstate guest" : "Suspend guest"}</Button>
          {selected && <Modal title={selected.suspendedAt ? "Reinstate guest?" : "Suspend guest?"}
            description={selected.suspendedAt ? "This lifts only the guest suspension in STYRIMP. Customer suspension, the Entra role and enabled modules still apply."
              : "This guest loses access to STYRIMP immediately, including in an open session. Open requests stay in place."}
            isBusy={busy} onClose={() => select(undefined)} footer={<>
              <Button variant="outline" disabled={busy} onClick={() => select(undefined)}>Cancel</Button>
              <Button variant={selected.suspendedAt ? "default" : "destructive"} disabled={busy} onClick={() => save(selected)}>
                {busy ? "Saving access…" : selected.suspendedAt ? "Reinstate guest" : "Suspend guest"}</Button>
            </>}>
            <p>{selected.displayName || selected.email || selected.entraOid} · {selected.customer}</p>
            <p>Object ID · {selected.entraOid}</p>
            <p>The Entra account and access to everything else in the directory stay unchanged. This does not affect the customer or anyone else.</p>
          </Modal>}
        </>} />}
  </div>
}
