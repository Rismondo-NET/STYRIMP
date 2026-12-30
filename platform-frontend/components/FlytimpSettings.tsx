"use client"

import { OverlayGuard } from "@/components/ui/overlay-guard"
import { useCallback, useRef, useState, type FormEvent } from "react"
import { useSearchParams } from "next/navigation"
import { useServerPages, type ServerPage } from "./inventory/useServerPages"
import { Building2 } from "lucide-react"
import SettingsNav from "@/components/SettingsNav"
import { InventoryTable, type Column, type InventorySort } from "@/components/inventory/InventoryTable"
import { Button } from "@/components/ui/button"
import { Badge } from "@/components/ui/badge"
import { formatDate, formatDateTime } from "@/lib/datetime"
import { buildConsoleLinks } from "@/lib/navigation"

import { connectionLabels as labels, FlytimpStatus, portalVisibility, reportAge, useReportClock } from "./FlytimpStatus"

type Connection = {
  customerId: string; name: string; tenantId: string; status: string
  linked: boolean; state: keyof typeof labels; readyReason: string | null; userErrorReason: string | null
  baseUrl: string | null; flytimpCustomerName: string | null; showToCustomer: boolean; portalVisible?: boolean
  credentialExpiresAt: string | null; summaryAt: string | null; lastAttemptAt: string | null
}
type Row = Connection & { id: string }
type Page = ServerPage<Row> & { addresses: string[]; linked: Connection | null }
const defaultSort = { key: "customer", descending: false }
type Match = { flytimpCustomerId: string; flytimpCustomerName: string; tenantId: string }
const status = (row: Row) => labels[row.state]
const columns = (now: number): Column<Row>[] => [
  { key: "customer", label: "Customer", width: 240, min: 145, max: 440, text: row => row.name },
  { key: "state", label: "Connection", width: 158, min: 130, max: 280, text: status,
    cell: row => <Badge variant={row.state === "ready" ? "success" : row.state === "needs_attention" ? "pending" : row.state === "unavailable" ? "destructive" : "neutral"}>{status(row)}</Badge> },
  { key: "workspace", label: "FLYTIMP customer", width: 185, min: 125, max: 400, text: row => row.flytimpCustomerName },
  { key: "address", label: "Address", width: 240, min: 120, max: 500, text: row => row.baseUrl },
  { key: "expiry", label: "Credential expiry", width: 162, min: 120, max: 300, text: row => formatDate(row.credentialExpiresAt), sort: row => row.credentialExpiresAt },
  { key: "report", label: "Saved report", width: 174, min: 125, max: 300, text: row => reportAge(row.summaryAt, now), sort: row => row.summaryAt },
  { key: "visible", label: "Customer portal", width: 210, min: 120, max: 300, text: row => portalVisibility(row, row.status === "active") },
]
const defaults = { keys: ["customer", "state", "workspace", "report", "visible"], widths: {}, height: 56 }

export default function FlytimpSettings({ userId, request = fetch, preview = false }: { userId: string; request?: typeof fetch; preview?: boolean }) {
  const now = useReportClock()
  const params = useSearchParams()
  const customer = params.get("customerId")
  const opened = params.get("setup") === "1" && customer && (preview || /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(customer))
    ? customer : undefined
  const [search, setSearch] = useState("")
  const [view, setView] = useState("")
  const [sort, setSort] = useState(defaultSort)
  const query = new URLSearchParams({ search, view, sort: sort.key, direction: sort.descending ? "desc" : "asc" })
  // Include the changed connection on refresh even if its new state leaves this view.
  const changed = useRef<string | undefined>(undefined)
  const send = useCallback((url: string, init?: RequestInit) => {
    const id = changed.current ?? opened
    if (id && !url.includes("&cursor=")) url += "&customerId=" + encodeURIComponent(id)
    return request(url, init)
  }, [opened, request])
  // No refresh by itself. It could close a form that is being filled in.
  const list = useServerPages<Row, Page>("/api/v1/admin/flytimp/page", query.toString(), send, { live: false })
  const page = list.page
  const rows = page?.items ?? []
  const linked = page?.linked
  const [counts, setCounts] = useState<Record<string, number>>({})
  if (list.denied && Object.keys(counts).length) setCounts({})
  if (page && counts !== page.counts) setCounts(page.counts)
  const options = { "": "All", ...Object.fromEntries(Object.entries(labels).filter(([key]) => key in counts || key === view)) }
  return <div className="portal-page-stack">
    <header className="portal-page-title"><h1 className="page-heading">FLYTIMP</h1></header>
    <SettingsNav active="flytimp" preview={preview} />
    {list.failure && !Object.keys(counts).length ? <p role="alert">Could not load FLYTIMP connections. Reload the page.</p>
      : <InventoryTable selectable={false} key={customer} noun="customers" label="FLYTIMP connections" storageKey={`styrimp:inventory:flytimp:${userId}`}
        rows={rows} total={page?.total ?? 0} detailRows={linked ? [...rows, { ...linked, id: linked.customerId }] : rows}
        columns={columns(now)} defaults={defaults} opened={page ? opened : undefined}
        server={{ ...list, nextCursor: page?.nextCursor ?? null }}
        order={{ sort, change: (next?: InventorySort) => setSort(next ?? defaultSort) }}
        category={{ initial: "", value: view, counts, options, label: "Connection status", change: setView }} filters={[]}
        search={search} placeholder="Search customers or addresses" onSearch={value => setSearch(value.slice(0, 256))}
        clear={() => { setSearch(""); setView("") }}
        identity={row => ({ icon: <Building2 size={22} aria-hidden="true" />, secondary: row.status === "suspended" ? "Suspended" : row.tenantId, copy: row.tenantId })}
        empty={<p className="empty-panel">{Object.keys(counts).length > 1 ? "No matching customers. Try another name or address." : "Add a customer before setting up FLYTIMP."}</p>}
        details={row => <ConnectionDetails key={row.id} row={row} addresses={page?.addresses ?? []} request={request}
          reload={() => { changed.current = row.id; return list.refresh() }} preview={preview} />} />}
  </div>
}

function ConnectionDetails({ row, addresses, request, reload, preview }: {
  row: Row; addresses: string[]; request: typeof fetch; reload: () => Promise<unknown>; preview: boolean
}) {
  const [editing, setEditing] = useState(false)
  const [confirm, setConfirm] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [notice, setNotice] = useState("")
  const [match, setMatch] = useState<Match>()
  const [address, setAddress] = useState(row.baseUrl ?? addresses[0] ?? "")
  const [typed, setTyped] = useState(false)
  const suspended = row.status !== "active"
  const links = buildConsoleLinks({ variant: "admin", roles: ["Partner.Admin"], customerId: row.id, preview })
  const path = `/api/v1/admin/customers/${encodeURIComponent(row.id)}/flytimp`

  async function change(method: string, suffix = "", body?: object) {
    setBusy(true)
    setError("")
    setNotice("")
    try {
      const response = await request(path + suffix, { method, cache: "no-store",
        ...(body && { headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }) })
      const result = await response.json()
      if (!response.ok) {
        setMatch(undefined)
        setError(result.message || "Could not confirm the connection. Reload the page.")
        return
      }
      if (suffix === "/test") {
        setMatch(result)
        return
      }
      setMatch(undefined)
      setEditing(false)
      setConfirm(false)
      setTyped(false)
      setNotice(result.message || "Connection checked.")
      await reload()
    } catch {
      setMatch(undefined)
      setError("Could not confirm the result. Reload the page before trying again.")
    } finally {
      setBusy(false)
    }
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const fields = new FormData(event.currentTarget)
    const input = { baseUrl: address, credential: fields.get("credential") }
    if (!match) void change("POST", "/test", input)
    else void change("PUT", "", { ...input, credentialExpiresAt: fields.get("expiry") || null, flytimpCustomerId: match.flytimpCustomerId })
  }

  const unsaved = editing || confirm || typed || Boolean(match)
  return <section className="customer-column flytimp-connection">
    <OverlayGuard busy={busy} dirty={unsaved} />
    {suspended && <p className="notice-banner notice-banner-warning">This customer is suspended. Reactivate the customer before setting up or checking FLYTIMP.</p>}
    {error && <p role="alert" className="field-error-text">{error}</p>}
    {notice && <p role="status">{notice}</p>}
    <FlytimpStatus data={row} active={!suspended} />
    {row.linked && <>
      <div>
        <h3>FLYTIMP customer {row.flytimpCustomerName}</h3>
        <p className="detail-mono">{row.baseUrl}</p>
      </div>
      <div>
        <p>{row.readyReason || row.userErrorReason}</p>
        <p className="table-secondary-text">Last read attempt {formatDateTime(row.lastAttemptAt, "unknown")}</p>
        <p className="table-secondary-text">Credential expiry {formatDate(row.credentialExpiresAt, "not recorded")}</p>
      </div>
      <a className="summary-link" href={links.customer + "#portal-access"}>Open portal access</a>
      {!editing && !confirm && <div className="customers-section-heading">
        {!suspended && <>
          <Button size="sm" disabled={busy} onClick={() => void change("POST", "/refresh")}>Check now</Button>
          <Button size="sm" variant="outline" disabled={busy} onClick={() => { setAddress(row.baseUrl!); setEditing(true); setNotice("") }}>Replace credential</Button>
        </>}
        <Button size="sm" variant="ghost" className="customers-danger-action" disabled={busy} onClick={() => setConfirm(true)}>Unlink FLYTIMP</Button>
      </div>}
      {confirm && <>
        <p>Remove the report and saved credential? Revoke the credential in FLYTIMP too.</p>
        <div className="customers-section-heading">
          <Button variant="ghost" disabled={busy} onClick={() => setConfirm(false)}>Cancel</Button>
          <Button variant="destructive" disabled={busy} onClick={() => void change("DELETE")}>Confirm unlink</Button>
        </div>
      </>}
    </>}
    {!suspended && (!row.linked || editing) && <form className="customer-column" onSubmit={submit} onInput={event => { setTyped(true); if ((event.target as HTMLInputElement).name !== "expiry") setMatch(undefined) }}>
      <p className="table-secondary-text">In FLYTIMP under Automation &gt; API access &amp; reviews, create a credential for this customer only with reporting:read and update-health:read.</p>
      <label className="customer-field"><span className="field-label">FLYTIMP address</span>
        <input className="ui-input" name="address" type="url" required disabled={busy} list="flytimp-addresses" value={address}
          onChange={event => setAddress(event.target.value)} placeholder="https://software.example.com" /></label>
      <datalist id="flytimp-addresses">{addresses.map(url => <option key={url} value={url} />)}</datalist>
      {row.linked && <p className="table-secondary-text">Changing the address or FLYTIMP customer turns off portal visibility. You can enable it again in Portal permissions.</p>}
      <label className="customer-field"><span className="field-label">Credential</span>
        <input className="ui-input" name="credential" type="password" autoComplete="new-password" required disabled={busy} maxLength={4096} /></label>
      <label className="customer-field"><span className="field-label">Expiry date (optional)</span>
        <input className="ui-input" name="expiry" type="date" disabled={busy} /></label>
      {match && <p role="status">FLYTIMP customer <strong>{match.flytimpCustomerName}</strong> matches {row.name}. Tenant ID <span className="detail-mono">{match.tenantId}</span></p>}
      <div className="customers-section-heading">
        <Button type="submit" disabled={busy}>{match ? "Save connection" : "Test connection"}</Button>
        {editing && <Button type="button" variant="ghost" disabled={busy} onClick={() => { setEditing(false); setMatch(undefined); setTyped(false); setError("") }}>Cancel</Button>}
      </div>
    </form>}
  </section>
}
