"use client"

import { useEffect, useId, useRef, useState } from "react"
import { ChevronDown, ChevronRight } from "lucide-react"
import { Button } from "@/components/ui/button"
import { Badge } from "@/components/ui/badge"
import { Match, SearchField } from "@/components/ui/search"
import { useTableSort } from "@/components/ui/table-sort"
import { useBusy } from "@/lib/busy"
import { awaitsApproval } from "@/lib/dashboard-data"
import { formatDateTime } from "@/lib/datetime"
import type { LicenseCommerceActionSummary, LicenseSubscriptionSummaryItem } from "@/types/customers"
import { findCatalogOfferByAction } from "./catalog"
import { ProductMark } from "./ProductMark"
import RequestDialog from "./RequestDialog"
import styles from "./Requests.module.css"

export type RequestSender = (path: string, init?: RequestInit) => Promise<Response>
export type RequestItem = LicenseCommerceActionSummary & { customerName?: string }
type UpdateRequests = (update: (rows: RequestItem[]) => RequestItem[]) => void
type Props = {
  audience: "admin" | "customer"
  actions: RequestItem[]
  requestId?: string | null
  updateRequests: UpdateRequests
  subscriptions?: LicenseSubscriptionSummaryItem[]
  allCustomers?: boolean
  azure?: boolean
  /** The filter from the address, and where a change is kept, so it stays when the customer changes. */
  view?: { status?: string | null; search?: string | null; keep: (view: { status: string; search: string }) => void }
  send?: RequestSender
}
const labels: Record<string, string> = {
  pending_approval: "Waiting for approval", approved: "Approved, to order", executed: "Completed",
  rejected: "Rejected", cancelled: "Withdrawn", failed: "Failed", executing: "In progress",
}
const filters = ["pending_approval", "approved", "executed", "rejected", "cancelled"]
const types: Record<string, string> = {
  buy: "New licenses", change_quantity: "Change seat count", suspend: "Suspend subscription",
  reactivate: "Reactivate subscription", cancel: "Cancel subscription",
  azure_plan_create: "New Azure plan", azure_subscription_create: "New Azure subscription",
}
const decisions = {
  approve: { label: "Approve request", result: "Request approved." },
  reject: { label: "Reject request", result: "Request rejected." },
  complete: { label: "Mark completed", result: "Request marked as completed." },
  cancel: { label: "Withdraw request", result: "Request withdrawn." },
  delete: { label: "Delete request", result: "Request deleted." },
}
type Decision = keyof typeof decisions
const date = formatDateTime
const status = (row: RequestItem) => awaitsApproval(row) ? "pending_approval" : row.status
const isOpen = (row: RequestItem) => awaitsApproval(row) || row.status === "approved"
const creator = (row: RequestItem) => row.createdByDisplayName || row.createdByEmail || "Not recorded"
const terms: Record<string, string> = { P1M: "1 month", P1Y: "1 year", P3Y: "3 years" }

function Details({ row, admin, onDelete }: { row: RequestItem; admin: boolean; onDelete?: () => void }) {
  const facts = [
    ["Requested by", creator(row)], ["Requested", date(row.createdAt)], ["Updated", date(row.updatedAt)],
    ["Subscription ID", row.partnerCenterSubscriptionId], ["Offer ID", row.targetOfferId], ["SKU", row.targetSkuId],
    ["Term", row.termDuration && terms[row.termDuration]], ["Billing plan", row.billingPlan],
    ["Offer check", admin && row.offerChecked === false && "The catalogue was unavailable. Check the offer before ordering."],
    ["Request note", row.confirmationNote], ["Decision", row.decidedAt && labels[row.status]],
    ["Decided by", row.decidedByDisplayName], ["Decision date", row.decidedAt && date(row.decidedAt)],
    [row.status === "rejected" ? "Reason" : "Decision note", row.decisionNote],
    ["Failure reason", row.status === "failed" && row.failureReason],
  ]
  return <div className={styles.details}>
    <dl>{facts.map(([label, value]) => value ? <div key={String(label)}><dt>{label}</dt><dd>{value}</dd></div> : null)}</dl>
    {onDelete && <Button type="button" size="sm" variant="outline" onClick={onDelete}>Delete request...</Button>}
  </div>
}

/** A conflict replaces the rows of one customer. The others keep what is on screen. */
export function replaceCustomerRequests(current: RequestItem[], row: RequestItem, fresh: RequestItem[]) {
  return [
    ...current.filter(item => item.customerId !== row.customerId),
    ...fresh.map(item => ({ ...item, customerName: item.customerName ?? row.customerName })),
  ]
}

export default function RequestsTable({ audience, requestId, actions, subscriptions = [], allCustomers, updateRequests, azure, view, send = fetch }: Props) {
  const id = useId()
  const sort = useTableSort({ column: "updated", descending: true })
  const defaultFilter = azure ? "all" : "open"
  const [filter, setFilterState] = useState(view?.status && ["open", "all", ...filters].includes(view.status) ? view.status : defaultFilter)
  const [search, setSearchState] = useState(view?.search ?? "")
  // A linked request shows whatever the filter is, until somebody filters.
  const [filtered, setFiltered] = useState(false)
  function show(status: string, text: string) {
    setFilterState(status)
    setSearchState(text)
    setFiltered(true)
    view?.keep({ status: status === defaultFilter ? "" : status, search: text })
  }
  const linked = actions.find(row => row.id === requestId)
  const [expanded, setExpanded] = useState<string | null>(linked?.id ?? null)
  const target = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    if (requestId) {
      target.current?.focus({ preventScroll: true })
      target.current?.scrollIntoView({ block: "center" })
    }
  }, [requestId])
  const [busy, setBusy] = useState<string[]>([])
  useBusy(busy.length > 0)
  const [dialog, setDialog] = useState<{ row: RequestItem; decision: Decision } | null>(null)
  const [note, setNote] = useState("")
  const [notice, setNotice] = useState<{ message: string; error?: boolean } | null>(null)
  const admin = audience === "admin"
  const title = (row: RequestItem) => {
    if (row.actionType === "azure_plan_create") return "Azure plan"
    if (row.actionType === "azure_subscription_create" || row.azureSubscription)
      return row.targetAzureSubscriptionName || row.partnerCenterSubscriptionId || "Azure subscription"
    const subscription = row.partnerCenterSubscriptionId && subscriptions.find(item => item.partnerCenterSubscriptionId === row.partnerCenterSubscriptionId)
    return (subscription && subscription.friendlyName) || row.productTitle || findCatalogOfferByAction(row)?.title ||
      row.targetSkuId || row.targetOfferId || row.partnerCenterSubscriptionId || "Subscription"
  }
  const actionText = (row: RequestItem) => types[row.actionType] || "Subscription request"
  const needle = search.trim().toLowerCase()
  const counts: Record<string, number> = { open: 0, all: actions.length }
  for (const row of actions) {
    const key = status(row)
    counts[key] = (counts[key] ?? 0) + 1
    if (isOpen(row)) counts.open++
  }
  const rows = sort.order(actions.filter(row => {
    if (row === linked && !filtered) return true
    if (filter === "open" ? !isOpen(row) : filter !== "all" && status(row) !== filter) return false
    return !needle || [row.customerName, title(row), actionText(row), creator(row), row.partnerCenterSubscriptionId,
      row.targetOfferId, row.targetSkuId, row.confirmationNote, row.decisionNote].join(" ").toLowerCase().includes(needle)
  }), { customer: row => row.customerName, quantity: row => row.requestedQuantity ?? row.requestedSeatDelta, updated: row => Date.parse(row.updatedAt) })
  const showActions = rows.some(row => row.canCancel || row.canDecide || row.canComplete)

  // One change per customer at a time, so a slow answer never puts an older list over a newer decision.
  const held = new Set(actions.filter(row => busy.includes(row.id)).map(row => row.customerId))

  function ask(row: RequestItem, decision: Decision) {
    setNote("")
    setDialog({ row, decision })
  }

  async function change(row: RequestItem, decision: Decision) {
    const path = `/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(row.customerId)}/${azure ? "azure" : "licenses"}/actions`
    const item = `${path}/${encodeURIComponent(row.id)}`
    setBusy(current => [...current, row.id])
    setNotice(null)
    try {
      const response = decision === "delete" ? await send(item, { method: "DELETE" })
        : !admin ? await send(`${item}/cancel`, { method: "POST" })
        : await send(`${item}/decision`, { method: "POST", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ decision, note: decision === "complete" || decision === "reject" ? note.trim() || null : null }) })
      const data = await response.json().catch(() => null)
      if (response.status === 409 || response.status === 404) {
        const fresh = await send(allCustomers ? "/api/v1/admin/requests" : path, { cache: "no-store" })
        const data = fresh.ok ? await fresh.json() : null
        const list = allCustomers ? data?.items?.filter((item: RequestItem) => item.customerId === row.customerId) : data
        if (!Array.isArray(list) || list.some(item => item.customerId !== row.customerId)) throw new Error()
        updateRequests(current => allCustomers ? replaceCustomerRequests(current, row, list) : list)
        setNotice({ message: "This request changed. The list has been refreshed. Check its status before trying again.", error: true })
      } else if (!response.ok) {
        setNotice({ message: data?.message || "The change could not be saved. Check the request and try again.", error: true })
        return
      } else {
        if (data?.id !== row.id || (decision !== "delete" && (data.customerId !== row.customerId || !data.status))) throw new Error()
        updateRequests(current => decision === "delete" ? current.filter(item => item.id !== row.id)
          : current.map(item => item.id === row.id ? { ...data, customerName: item.customerName } : item))
        setNotice({ message: decisions[decision].result })
      }
      window.dispatchEvent(new Event("requests-changed"))
    } catch {
      setNotice({ message: "The change could not be confirmed. Reload the list before trying again.", error: true })
    } finally {
      setDialog(current => current?.row.id === row.id ? null : current)
      setBusy(current => current.filter(key => key !== row.id))
    }
  }

  return <div className="license-requests-stack license-console-page" id="requests">
    <section aria-labelledby={id}>
      {azure ? <div className="license-requests-heading"><h2 id={id}>Requests</h2></div> : <h2 className="sr-only" id={id}>Submitted requests</h2>}
      {requestId && !linked && <p role="status">This request is no longer available. Check the list below.</p>}
      {notice && <div role={notice.error ? "alert" : "status"} className={notice.error ? "notice-banner notice-banner-error" : "notice-banner notice-banner-success"}>{notice.message}</div>}
      <div className="license-console-toolbar-strip">
        <SearchField className="license-console-toolbar-search" label="Search requests" placeholder={allCustomers ? "Search by customer or item" : "Search requests"} value={search} onChange={text => show(filter, text)} />
        <label className="license-console-toolbar-compact"><span className="sr-only">Request status</span>
          <select className="ui-input" value={filter} onChange={event => show(event.target.value, search)}>
            <option value="open">Open ({counts.open})</option>
            <option value="all">All statuses ({counts.all})</option>
            {filters.map(key => <option key={key} value={key}>{key === "approved" ? "To order" : labels[key]} ({counts[key] ?? 0})</option>)}
          </select>
        </label>
        {search || filter !== defaultFilter ? <Button variant="ghost" onClick={() => show(defaultFilter, "")}>Clear filters</Button> : null}
      </div>
      {!rows.length ? <div className="empty-panel" role="status">{!actions.length
        ? (azure ? "No Azure requests yet. Submitted requests will appear here." : "No requests yet. License and Azure requests will appear here.")
        : !needle && filter === "open" ? <>No open requests. <Button variant="outline" onClick={() => show("all", search)}>Show all requests</Button></>
        : "No requests match. Try another status or clear the search."}</div>
        : <div className="table-wrap autopilot-table-wrap">
          <table className={`ui-table ${styles.table}`} aria-labelledby={id}>
            <thead><tr><th scope="col">Request</th>{allCustomers && sort.header("customer", "Customer")}<th scope="col">Status</th>
              {!azure && sort.header("quantity", "Quantity")}<th scope="col">Requested by</th>{sort.header("updated", "Updated")}
              {showActions && <th scope="col">Actions</th>}</tr></thead>
            {rows.map(row => {
              const open = expanded === row.id
              const saving = busy.includes(row.id)
              const key = status(row)
              const Icon = open ? ChevronDown : ChevronRight
              const name = title(row)
              return <tbody key={row.id} aria-busy={saving}>
                <tr>
                  <td><button type="button" ref={row === linked ? target : undefined} className={styles.expand} aria-expanded={open} onClick={() => setExpanded(open ? null : row.id)}>
                    <Icon size={16} aria-hidden="true" /><ProductMark title={row.actionType.startsWith("azure_") || row.azureSubscription ? "Azure" : name} /><span><strong><Match text={name} query={search} /></strong>
                      <span className="table-secondary-text">{actionText(row)}{admin && isOpen(row) && row.offerChecked === false && " · Offer not checked"}</span></span>
                  </button></td>
                  {allCustomers && <td data-label="Customer"><Match text={row.customerName ?? "Unknown customer"} query={search} /></td>}
                  <td data-label="Status"><Badge variant="outline" className={key === "pending_approval" ? "license-pill warning" : key === "executed" ? "license-pill success"
                    : key === "rejected" || key === "failed" ? "license-pill danger" : key === "approved" ? "license-pill info" : "license-pill neutral"}>{labels[key] || "Unknown"}</Badge></td>
                  {!azure && <td data-label="Quantity">{row.requestedQuantity ?? (row.requestedSeatDelta ? `${row.requestedSeatDelta > 0 ? "+" : ""}${row.requestedSeatDelta}` : "—")}</td>}
                  <td data-label="Requested by"><Match text={creator(row)} query={search} /></td>
                  <td data-label="Updated"><time dateTime={row.updatedAt}>{date(row.updatedAt)}</time></td>
                  {showActions && <td><div className={styles.actions}>
                    {saving ? <span role="status">Saving request...</span> : <>
                      {row.canDecide && <><Button size="sm" disabled={held.has(row.customerId)} onClick={() => void change(row, "approve")}>Approve</Button>
                        <Button size="sm" variant="outline" disabled={held.has(row.customerId)} onClick={() => ask(row, "reject")}>Reject...</Button></>}
                      {row.canComplete && <Button size="sm" disabled={held.has(row.customerId)} onClick={() => ask(row, "complete")}>Mark completed...</Button>}
                      {row.canCancel && <Button size="sm" variant="ghost" disabled={held.has(row.customerId)} onClick={() => ask(row, "cancel")}>Withdraw</Button>}
                    </>}
                  </div></td>}
                </tr>
                {open && <tr><td colSpan={(azure ? 4 : 5) + Number(Boolean(allCustomers)) + Number(showActions)}>
                  <Details row={row} admin={admin} onDelete={row.canDelete && !held.has(row.customerId) ? () => ask(row, "delete") : undefined} />
                </td></tr>}
              </tbody>
            })}
          </table>
        </div>}
      {dialog && <RequestDialog title={decisions[dialog.decision].label} submit={decisions[dialog.decision].label}
        onClose={() => setDialog(null)} onSubmit={() => void change(dialog.row, dialog.decision)} busy={busy.includes(dialog.row.id)}
        disabled={held.has(dialog.row.customerId) || (dialog.decision === "reject" && !note.trim())} destructive={dialog.decision === "delete" || dialog.decision === "reject"}>
        <p>{dialog.row.customerName && <>{dialog.row.customerName} · </>}<strong>{title(dialog.row)}</strong> · {actionText(dialog.row)}</p>
        {dialog.decision === "delete" ? <p>This permanently removes the request and its notifications. The audit record will remain.</p>
          : dialog.decision === "cancel" ? <p>Withdraw this request? Its history will remain visible.</p>
          : <label><span className="field-label">{dialog.decision === "reject" ? "Reason for rejection" : "Order reference or note (optional)"}</span>
            <textarea className="ui-textarea" value={note} onChange={event => setNote(event.target.value)} required={dialog.decision === "reject"} maxLength={500} autoFocus />
            <span className="field-helper-text">Visible to the customer. Up to 500 characters.</span>
          </label>}
      </RequestDialog>}
    </section>
  </div>
}
