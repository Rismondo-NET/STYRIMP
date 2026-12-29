"use client"

import { createPortal } from "react-dom"
import type { useRequestPages } from "./useRequestPages"
import { useId, useRef, useState, type ReactNode } from "react"
import { Button } from "@/components/ui/button"
import { Badge } from "@/components/ui/badge"
import { InventoryTable, CopyValue, type Column } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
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
export type View = { status: string; search: string; type: string }
type Props = {
  userId: string
  audience: "admin" | "customer"
  actions: RequestItem[]
  requestId?: string | null
  updateRequests: UpdateRequests
  subscriptions?: LicenseSubscriptionSummaryItem[]
  allCustomers?: boolean
  exportTarget?: HTMLDivElement | null
  server?: ReturnType<typeof useRequestPages>
  azure?: boolean
  /** The filter from the address, and where a change is kept, so it stays when the customer changes. */
  view?: { [key in keyof View]?: string | null } & { keep: (view: View) => void }
  send?: RequestSender
}
const labels: Record<string, string> = {
  pending_approval: "Waiting for approval", approved: "Approved, to order", executed: "Completed",
  rejected: "Rejected", cancelled: "Withdrawn", failed: "Failed", executing: "In progress",
}
const customerLabels: Record<string, string> = {
  ...labels, approved: "Awaiting order", executing: "Awaiting an update",
}
const nextSteps: Record<string, string> = {
  pending_approval: "Your partner will review the request.",
  approved: "Your partner still needs to place the order or make the change.",
  executed: "Your partner has marked this request completed. Contact them if the change is missing.",
  rejected: "Check the reason before submitting another request.",
  cancelled: "No further action is needed.",
  failed: "Contact your partner before trying again.",
}
const statuses = {
  open: "Open", pending_approval: "To approve", approved: "To order", executed: "Completed",
  rejected: "Rejected", cancelled: "Withdrawn", failed: "Failed", all: "All",
}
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

const amount = (row: RequestItem) => row.requestedQuantity != null ? String(row.requestedQuantity)
  : row.requestedSeatDelta ? `${row.requestedSeatDelta > 0 ? "+" : ""}${row.requestedSeatDelta}` : ""

export function requestView(view?: Partial<Record<keyof View, string | null>>, initial = "open"): View {
  return {
    status: view?.status && Object.hasOwn(statuses, view.status) ? view.status : initial,
    search: view?.search?.slice(0, 256) ?? "", type: view?.type && Object.hasOwn(types, view.type) ? view.type : "",
  }
}

function Details({ row, admin }: { row: RequestItem; admin: boolean }) {
  const state = status(row)
  const decision = row.status === "executed" ? row.executedAt ?? row.decidedAt : row.decidedAt
  const facts: [label: string, value: ReactNode, copy?: boolean][] = [
    ["Customer", admin && row.customerName], ["Status", (admin ? labels : customerLabels)[state] || "Unknown"], ["Quantity", amount(row)],
    ["Requested by", creator(row)], ["Requested", date(row.createdAt)], ["Updated", (admin || !decision && row.updatedAt !== row.createdAt) && date(row.updatedAt)],
    ["Subscription ID", row.partnerCenterSubscriptionId, true], ["Offer ID", row.targetOfferId, true], ["SKU", row.targetSkuId, true],
    ["Term", row.termDuration && terms[row.termDuration]], ["Billing plan", row.billingPlan],
    ["Offer check", admin && row.offerChecked === false && "The catalogue was unavailable. Check the offer before ordering."],
    ["Request note", row.confirmationNote], ["Decision", admin && row.decidedAt && labels[row.status]],
    ["Decided by", row.decidedByDisplayName], [admin ? "Decision date" : row.status === "approved" ? "Approved" : customerLabels[state] ?? "Decision", decision && date(decision)],
    [row.status === "rejected" ? "Reason" : "Decision note", row.decisionNote],
    ["Failure reason", row.status === "failed" && row.failureReason],
    ["Next step", !admin && (nextSteps[state] ?? "Contact your partner for an update.")],
  ]
  return facts.map(([label, value, copy]) => value ? <div key={label}><span>{label}</span><span className={styles.value}>{value}</span>
    {copy && <CopyValue label={label} value={String(value)} />}
  </div> : null)
}

/** Whether the request is still the one the person decided on, and the decision is still allowed. */
export function stillOpen(actions: RequestItem[], read: RequestItem, decision: Decision) {
  const row = actions.find(item => item.id === read.id && item.customerId === read.customerId)
  if (!row || row.status !== read.status || row.updatedAt !== read.updatedAt) return false
  return Boolean({ approve: row.canDecide, reject: row.canDecide, complete: row.canComplete, cancel: row.canCancel, delete: row.canDelete }[decision])
}

export default function RequestsTable({ userId, audience, requestId, actions, subscriptions = [], allCustomers, updateRequests, azure, view, server, exportTarget, send = fetch }: Props) {
  const id = useId()
  const origin = useRef<number>(-1)
  const section = useRef<HTMLElement>(null)
  const initial = { status: azure && !view ? "all" : "open", search: "", type: "" }
  const [chosen, setChosen] = useState<View>(() => requestView(view, initial.status))
  const [filtered, setFiltered] = useState(false)
  function show(change: Partial<View>) {
    const next = { ...chosen, ...change }
    setChosen(next)
    setFiltered(true)
    view?.keep({ ...next, status: next.status === initial.status ? "" : next.status })
  }
  const linked = actions.find(row => row.id === requestId) ?? server?.linked
  const available = linked && !actions.includes(linked) ? [...actions, linked] : actions
  const [busy, setBusy] = useState<string[]>([])
  useBusy(busy.length > 0)
  const [dialog, setDialog] = useState<{ row: RequestItem; decision: Decision } | null>(null)
  const [note, setNote] = useState("")
  const [notice, setNotice] = useState<{ message: string; error?: boolean } | null>(null)
  const admin = audience === "admin"
  const wording = admin ? labels : customerLabels
  const categories = admin ? statuses : { ...statuses, pending_approval: "Waiting for approval", approved: "Awaiting order" }
  const title = (row: RequestItem) => {
    if (row.actionType === "azure_plan_create") return "Azure plan"
    if (row.actionType === "azure_subscription_create" || row.azureSubscription)
      return row.targetAzureSubscriptionName || row.partnerCenterSubscriptionId || "Azure subscription"
    const subscription = row.partnerCenterSubscriptionId && subscriptions.find(item => item.partnerCenterSubscriptionId === row.partnerCenterSubscriptionId)
    return row.productTitle || (subscription && subscription.friendlyName) || (!allCustomers && findCatalogOfferByAction(row)?.title) ||
      row.targetSkuId || row.targetOfferId || row.partnerCenterSubscriptionId || "Subscription"
  }
  const actionText = (row: RequestItem) => types[row.actionType] || "Subscription request"
  const needle = chosen.search.trim().toLowerCase()
  const matching = server ? actions : actions.filter(row => (!chosen.type || row.actionType === chosen.type) &&
    (!needle || [row.customerName, title(row), actionText(row), creator(row), row.partnerCenterSubscriptionId,
      row.targetOfferId, row.targetSkuId, row.confirmationNote, row.decisionNote].join(" ").toLowerCase().includes(needle)))
  const inStatus = (row: RequestItem, key: string) => key === "all" || (key === "open" ? isOpen(row) : status(row) === key)
  const counts = server?.counts ?? Object.fromEntries(Object.keys(statuses).map(key => [key, matching.filter(row => inStatus(row, key)).length]))
  const rows = server ? actions : matching.filter(row => inStatus(row, chosen.status))
  const showActions = allCustomers || rows.some(row => row.canCancel || row.canDecide || row.canComplete)

  // One change per customer at a time, so a slow answer never puts an older list over a newer decision.
  const held = new Set(available.filter(row => busy.includes(row.id)).map(row => row.customerId))

  function rememberRow(row: RequestItem) {
    origin.current = rows.findIndex(item => item.id === row.id)
  }

  function ask(row: RequestItem, decision: Decision) {
    rememberRow(row)
    setNote("")
    setDialog({ row, decision })
  }

  // The list refreshes behind an open dialog. A decision counts only for the request the person read.
  if (dialog && !busy.includes(dialog.row.id)) {
    if (!stillOpen(available, dialog.row, dialog.decision)) {
      setDialog(null)
      setNotice({ message: "This request changed. Nothing was saved. Check its status before trying again.", error: true })
    }
  }

  async function change(row: RequestItem, decision: Decision) {
    const path = `/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(row.customerId)}/${azure ? "azure" : "licenses"}/actions`
    const item = `${path}/${encodeURIComponent(row.id)}`
    if (decision === "approve") rememberRow(row)
    const index = origin.current
    const position = window.scrollY
    const address = window.location.search
    setBusy(current => [...current, row.id])
    setNotice(null)
    try {
      const response = decision === "delete" ? await send(item, { method: "DELETE" })
        : !admin ? await send(`${item}/cancel`, { method: "POST" })
        : await send(`${item}/decision`, { method: "POST", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ decision, note: decision === "complete" || decision === "reject" ? note.trim() || null : null }) })
      const data = await response.json().catch(() => null)
      if (response.status === 409 || response.status === 404) {
        if (server) await server.refresh()
        else {
          const fresh = await send(path, { cache: "no-store" })
          const list = fresh.ok ? await fresh.json() : null
          if (!Array.isArray(list) || list.some(item => item.customerId !== row.customerId)) throw new Error()
          updateRequests(() => list)
        }
        setNotice({ message: "This request changed. Check its current status before trying again.", error: true })
      } else if (!response.ok) {
        setNotice({ message: data?.message || "The change could not be saved. Check the request and try again.", error: true })
        return
      } else {
        if (data?.id !== row.id || (decision !== "delete" && (data.customerId !== row.customerId || !data.status))) throw new Error()
        if (server) await server.refresh()
        else updateRequests(current => decision === "delete" ? current.filter(item => item.id !== row.id)
          : current.map(item => item.id === row.id ? { ...data, customerName: item.customerName } : item))
        setNotice({ message: decisions[decision].result })
      }
      window.dispatchEvent(new Event("requests-changed"))
    } catch {
      setNotice({ message: "The change could not be confirmed. Reload the list before trying again.", error: true })
    } finally {
      setDialog(current => current?.row.id === row.id ? null : current)
      setBusy(current => current.filter(key => key !== row.id))
      if (server) requestAnimationFrame(() => {
        if (address !== window.location.search) return
        // Chrome anchors scrolling to the row that just moved to the top of the updated sort.
        // Keep the decision position and focus its replacement when the action disappears.
        if (document.activeElement !== document.body && !document.activeElement?.matches("tbody button[aria-haspopup=dialog]")) return
        window.scrollTo({ top: position, behavior: "instant" })
        const entry = (n: number) => section.current?.querySelector<HTMLButtonElement>(`tbody tr[aria-rowindex="${n + 2}"] [aria-haspopup=dialog]`)
        const target = entry(index) ?? entry(index - 1) ?? section.current?.querySelector<HTMLButtonElement>("button[aria-pressed=true]")
        target?.focus({ preventScroll: true })
      })
    }
  }

  // The row offers the next step only. The details offer all of them.
  function buttons(row: RequestItem, close?: () => void) {
    if (busy.includes(row.id)) return <span role="status">Saving request...</span>
    const disabled = held.has(row.customerId)
    const open = (decision: Decision) => { close?.(); ask(row, decision) }
    return <>
      {row.canCancel && (close || !(row.canDecide || row.canComplete)) && <Button size="sm" variant="outline" disabled={disabled} onClick={() => open("cancel")}>Withdraw...</Button>}
      {row.canDecide && <><Button size="sm" variant="outline" disabled={disabled} onClick={() => open("reject")}>Reject...</Button>
        <Button size="sm" variant={close ? "default" : "outline"} disabled={disabled} onClick={() => { close?.(); void change(row, "approve") }}>Approve</Button></>}
      {row.canComplete && <Button size="sm" variant={close ? "default" : "outline"} disabled={disabled} onClick={() => open("complete")}>Mark completed...</Button>}
    </>
  }

  const columns: Column<RequestItem>[] = [
    { key: "request", label: "Request", width: 230, min: 170, max: 600, text: title },
    ...(allCustomers ? [{ key: "customer", label: "Customer", width: 150, min: 110, max: 420, text: (row: RequestItem) => row.customerName ?? "Unknown customer",
      cell: (row: RequestItem) => <Match text={row.customerName ?? "Unknown customer"} query={chosen.search} /> }] : []),
    { key: "status", label: "Status", width: 160, min: 120, max: 300, text: row => wording[status(row)] || "Unknown",
      cell: row => {
        const key = status(row)
        return <Badge variant="outline" className={key === "pending_approval" ? "license-pill warning" : key === "executed" ? "license-pill success"
          : key === "rejected" || key === "failed" ? "license-pill danger" : key === "approved" ? "license-pill info" : "license-pill neutral"}>{wording[key] || "Unknown"}</Badge>
      } },
    { key: "quantity", label: "Quantity", width: 90, min: 80, max: 200, text: amount, sort: row => row.requestedQuantity ?? row.requestedSeatDelta },
    { key: "creator", label: "Requested by", width: 160, min: 110, max: 420, text: creator, cell: row => <Match text={creator(row)} query={chosen.search} /> },
    { key: "updated", label: "Updated", width: 140, min: 110, max: 300, text: row => date(row.updatedAt), sort: row => Date.parse(row.updatedAt) },
    { key: "created", label: "Requested", width: 140, min: 110, max: 300, text: row => date(row.createdAt), sort: row => Date.parse(row.createdAt) },
    { key: "actions", label: "Actions", width: 196, min: 130, max: 420, sortable: false, text: row => row.canDecide ? "Approve or reject" : row.canComplete ? "Order" : row.canCancel ? "Withdraw" : "",
      cell: row => row.canCancel || row.canDecide || row.canComplete ? <div className={styles.actions}>{buttons(row)}</div> : "—" },
  ]
  const present = new Set(actions.map(row => row.actionType))
  const kept = ["request", ...(allCustomers ? ["customer"] : []), "status", ...(azure || allCustomers ? [] : ["quantity"]),
    ...(showActions ? ["actions"] : ["creator"]), "updated"]

  return <div className={`license-requests-stack license-console-page ${styles.requests}`} id="requests">
    <section ref={section} aria-labelledby={id}>
      {azure && !view ? <div className="license-requests-heading"><h2 id={id}>Requests</h2></div> : <h2 className="sr-only" id={id}>Submitted requests</h2>}
      {requestId && !filtered && !linked && !server?.loading && !server?.failure && <p role="status">This request is no longer available. Check the list below.</p>}
      {notice && <div role={notice.error ? "alert" : "status"} className={notice.error ? "notice-banner notice-banner-error" : "notice-banner notice-banner-success"}>{notice.message}</div>}
      <InventoryTable selectable={false} noun="requests" label={azure ? "Azure requests" : "Submitted requests"}
        storageKey={`styrimp:inventory:requests${allCustomers ? "-all" : azure ? "-azure" : ""}:${userId}`}
        server={server && { ...server, exportControl: keys => exportTarget && createPortal(<div className={styles.export}>
          {server.exportError && <span role="alert">{server.exportError}</span>}
          <Button variant="outline" disabled={server.loading || server.exporting || !server.total || server.total > 10000}
            onClick={() => void server.download(keys)}>{server.exporting ? "Exporting requests..." : `Export all matching (${server.total})`}</Button>
          <span>{server.total > 10000 ? "Narrow the filters to 10,000 requests or fewer." : "CSV with chosen columns · Limit 10,000"}</span>
        </div>, exportTarget) }}
        order={server?.order} total={server && server.counts.all != null ? server.total : undefined}
        rows={rows} detailRows={available} columns={columns} defaults={{ keys: kept, widths: {}, height: 56 }}
        initialSort={{ key: "updated", descending: true }} opened={filtered ? undefined : linked?.id}
        search={chosen.search} onSearch={search => show({ search: search.slice(0, 256) })} placeholder={allCustomers ? "Search requests" : "Item, person or note"}
        category={{ label: "Request status", options: categories, counts, value: chosen.status, initial: initial.status, change: status => show({ status }) }}
        filters={[{ label: "Request type", value: chosen.type, change: type => show({ type }),
          options: { "": "All request types", ...Object.fromEntries(Object.entries(types).filter(([key]) => server || present.has(key) || key === chosen.type)) } }]}
        clear={() => show(initial)}
        empty={<div className="empty-panel" role="status">{!(server ? server.counts.all || needle || chosen.type : actions.length)
          ? (azure ? "No Azure requests yet. Submitted requests will appear here." : "No requests yet. Submitted requests will appear here.")
          : !needle && !chosen.type && chosen.status === "open" ? <>No open requests. <Button variant="outline" onClick={() => show({ status: "all" })}>Show all requests</Button></>
          : "No requests match. Try another status or clear the filters."}</div>}
        identity={row => ({
          icon: <ProductMark title={row.actionType.startsWith("azure_") || row.azureSubscription ? "Azure" : title(row)} />,
          secondary: <>{actionText(row)}{amount(row) && ` · ${amount(row)}`}{admin && isOpen(row) && row.offerChecked === false && " · Offer not checked"}</>,
        })}
        details={row => <><div><span>Type</span>{actionText(row)}</div><Details row={row} admin={admin} />
          {row.canDelete && <Button size="sm" variant="outline" className={styles.remove} disabled={held.has(row.customerId)} onClick={() => ask(row, "delete")}>Delete request...</Button>}</>}
        actions={buttons} />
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
