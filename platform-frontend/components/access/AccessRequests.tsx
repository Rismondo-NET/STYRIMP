"use client"

import { useEffect, useRef, useState } from "react"
import { useInfiniteQuery } from "@tanstack/react-query"
import { ArrowLeft, UserRound } from "lucide-react"
import { InventoryTable, type Column } from "@/components/inventory/InventoryTable"
import { Badge } from "@/components/ui/badge"
import { formatDateTime } from "@/lib/datetime"
import { buildLinks } from "@/lib/navigation"
import { categories, read, type Page, type Person } from "@/lib/access-requests"
import { MissingApp, ReadProblem, useSettings } from "./CustomerSignIn"
import Review, { roleLabel } from "./Review"
import styles from "./Access.module.css"

const defaults = { keys: ["person", "customer", "status", "role", "requested"], widths: {}, height: 56 }
const columns: Column<Person>[] = [
  { key: "person", label: "Account", width: 280, min: 165, max: 600, sortable: false, text: p => p.displayName || p.email || p.objectId },
  { key: "customer", label: "Customer", width: 190, min: 120, max: 500, sortable: false, text: p => p.customer },
  { key: "status", label: "Status", width: 130, min: 100, max: 250, sortable: false, text: p => p.status,
    cell: p => <Badge variant={p.status === "Approved" ? "success" : p.status === "Pending" ? "pending" : "neutral"}>{p.status}</Badge> },
  { key: "role", label: "Role", width: 165, min: 105, max: 350, sortable: false, text: roleLabel },
  { key: "changes", label: "Change requests", width: 140, min: 110, max: 280, sortable: false, text: p => p.mayRequestChanges ? "May request" : "No" },
  { key: "requested", label: "Requested (Vienna)", width: 185, min: 130, max: 280, sortable: false, text: p => formatDateTime(p.requestedAt) },
  { key: "last", label: "Last sign-in (Vienna)", width: 190, min: 130, max: 280, sortable: false, text: p => formatDateTime(p.lastSignInAt, "Never") },
]

type Props = { userId: string; customerId?: string; unavailable?: boolean; preview?: boolean; request?: typeof fetch }

export default function AccessRequests({ userId, customerId, unavailable, preview, request = fetch }: Props) {
  const links = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview })
  const settings = useSettings(request)
  const [customer, setCustomer] = useState(customerId ?? "")
  const [state, setState] = useState("Pending")
  const [search, setSearch] = useState("")
  const [busy, setBusy] = useState(false)
  const [footer, setFooter] = useState<HTMLDivElement | null>(null)
  const [updated, setUpdated] = useState<Person>()
  const end = useRef<HTMLDivElement>(null)
  const params = new URLSearchParams({ state })
  if (customer) params.set("customerId", customer)
  if (search.trim()) params.set("search", search.trim())
  const list = useInfiniteQuery({
    queryKey: ["access-requests", params.toString()], enabled: !unavailable && Boolean(settings.data),
    retry: false, refetchOnWindowFocus: false, initialPageParam: "",
    queryFn: ({ pageParam, signal }) => read<Page>(request, "/requests?" + params + pageParam, signal),
    getNextPageParam: page => {
      const last = page.items.at(-1)
      if (page.more && last) return "&" + new URLSearchParams({ before: last.requestedAt, beforeId: last.id })
    },
  })
  const { hasNextPage, fetchNextPage, isFetching, isError } = list
  const rows = list.data?.pages.flatMap(page => page.items) ?? []
  useEffect(() => {
    if (!end.current || !hasNextPage || isFetching || isError) return
    const observer = new IntersectionObserver(entries => {
      if (entries.some(e => e.isIntersecting)) {
        observer.disconnect()
        void fetchNextPage()
      }
    }, { rootMargin: "300px" })
    observer.observe(end.current)
    return () => observer.disconnect()
  }, [hasNextPage, fetchNextPage, isFetching, isError, rows.length])

  const data = settings.data
  const counts = list.data?.pages[0].counts
  const totals: Record<string, number> = counts ? { Pending: counts.Pending ?? 0, Approved: counts.Approved ?? 0,
    Suspended: counts.Suspended ?? 0, Closed: (counts.Rejected ?? 0) + (counts.Revoked ?? 0) } : {}
  const clear = () => { setCustomer(""); setState("Pending"); setSearch("") }
  async function refresh(person: Person) {
    setUpdated(person)
    window.dispatchEvent(new Event("requests-changed"))
    await Promise.all([settings.refetch(), list.refetch()])
  }
  return <div className={`portal-page-stack ${styles.page}`}>
    <a className={`summary-link ${styles.back}`} href={links.customers}><ArrowLeft size={16} /> Customers</a>
    <header className="autopilot-page-header">
      <div><h1 className="page-heading">Access requests</h1>
        <p className="autopilot-stats">{customer ? data?.customers.find(c => c.id === customer)?.name : "All customers"}</p></div>
      <a className="summary-link" href={links.customerSignIn}>Customer sign-in</a>
    </header>
    {unavailable ? <p role="alert">This customer is unavailable. <a className="summary-link" href={links.accessRequests}>View all customers</a></p>
      : settings.error ? <ReadProblem error={settings.error} retry={settings.refetch} /> : !data ? <p role="status">Loading customer access…</p> : <>
        {!data.configured && <MissingApp href={links.customerSignIn} />}
        <InventoryTable noun="access requests" label="Access requests" storageKey={`styrimp:inventory:access:${userId}`}
          selectable={false} total={totals[state]} rows={rows} columns={columns} defaults={defaults}
          detailRows={updated && !rows.some(p => p.id === updated.id) ? [...rows, updated] : rows}
          category={{ label: "Access status", options: categories, initial: "Pending", value: state, change: setState, counts: totals }}
          filters={[{ label: "Customer", value: customer, change: setCustomer, options: { "": "All customers", ...Object.fromEntries(data.customers.map(c => [c.id, c.name])) } }]}
          search={search} placeholder="Search accounts or customers" onSearch={value => setSearch(value.slice(0, 256))} clear={clear}
          identity={p => ({ icon: <UserRound size={20} />, secondary: p.email || "No email supplied" })}
          empty={list.isPending || list.error ? null : search || customer ? <p>No matching requests. <button className="summary-link" onClick={clear}>Clear filters</button></p>
            : state !== "Pending" ? <p>No accounts in this category. Choose another status.</p>
            : data.configured && !data.customers.some(c => c.enabled)
              ? <p>No pending requests. People can only ask for access once sign-in is on for their customer. <a className="summary-link" href={links.customerSignIn}>Turn on customer sign-in</a></p>
              : <p>No pending requests. A request appears here when someone signs in with their organisation account.</p>}
          actions={() => <div className={styles.actions} ref={setFooter} />}
          details={person => <Review footer={footer} key={person.id} person={person} settings={data} busy={busy} setBusy={setBusy} refresh={refresh} request={request} />} />
        <div ref={end} className={styles.more} role="status">
          {list.error ? <ReadProblem error={list.error} retry={() => list.isFetchNextPageError ? fetchNextPage() : list.refetch()} />
            : isFetching ? "Loading access requests…" : !hasNextPage && rows.length ? "End of access requests" : null}
        </div>
      </>}
  </div>
}
