"use client"

import { useId, useState, type ReactNode } from "react"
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
type View = { status: string; search: string; type: string }
type Props = {
  userId: string
  audience: "admin" | "customer"
  actions: RequestItem[]
  requestId?: string | null
  updateRequests: UpdateRequests
  subscriptions?: LicenseSubscriptionSummaryItem[]
  allCustomers?: boolean
  azure?: boolean
  /** The filter from the address, and where a change is kept, so it stays when the customer changes. */
  view?: { [key in keyof View]?: string | null } & { keep: (view: View) => void }
  send?: RequestSender
}
const labels: Record<string, string> = {
  pending_approval: "Waiting for approval", approved: "Approved, to order", executed: "Completed",
  rejected: "Rejected", cancelled: "Withdrawn", failed: "Failed", executing: "In progress",
}
const statuses = {
  open: "Open", pending_approval: "To approve", approved: "To order", executed: "Completed",
  rejected: "Rejected", cancelled: "Withdrawn", all: "All",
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

function Details({ row, admin }: { row: RequestItem; admin: boolean }) {
  const facts: [label: string, value: ReactNode, copy?: boolean][] = [
    ["Customer", row.customerName], ["Status", labels[status(row)] || "Unknown"], ["Quantity", amount(row)],
    ["Requested by", creator(row)], ["Requested", date(row.createdAt)], ["Updated", date(row.updatedAt)],
    ["Subscription ID", row.partnerCenterSubscriptionId, true], ["Offer ID", row.targetOfferId, true], ["SKU", row.targetSkuId, true],
    ["Term", row.termDuration && terms[row.termDuration]], ["Billing plan", row.billingPlan],
    ["Offer check", admin && row.offerChecked === false && "The catalogue was unavailable. Check the offer before ordering."],
    ["Request note", row.confirmationNote], ["Decision", row.decidedAt && labels[row.status]],
    ["Decided by", row.decidedByDisplayName], ["Decision date", row.decidedAt && date(row.decidedAt)],
    [row.status === "rejected" ? "Reason" : "Decision note", row.decisionNote],
    ["Failure reason", row.status === "failed" && row.failureReason],
  ]
  return facts.map(([label, value, copy]) => value ? <div key={label}><span>{label}</span><span className={styles.value}>{value}</span>
    {copy && <CopyValue label={label} value={String(value)} />}
  </div> : null)
}

/** A conflict replaces the rows of one customer. The others keep what is on screen. */
export function replaceCustomerRequests(current: RequestItem[], row: RequestItem, fresh: RequestItem[]) {
  return [
    ...current.filter(item => item.customerId !== row.customerId),
    ...fresh.map(item => ({ ...item, customerName: item.customerName ?? row.customerName })),
  ]
}

/** Whether the request is still the one the person decided on, and the decision is still allowed. */
export function stillOpen(actions: RequestItem[], read: RequestItem, decision: Decision) {
  const row = actions.find(item => item.id === read.id && item.customerId === read.customerId)
  if (!row || row.status !== read.status || row.updatedAt !== read.updatedAt) return false
  return Boolean({ approve: row.canDecide, reject: row.canDecide, complete: row.canComplete, cancel: row.canCancel, delete: row.canDelete }[decision])
}

export default function RequestsTable({ userId, audience, requestId, actions, subscriptions = [], allCustomers, updateRequests, azure, view, send = fetch }: Props) {
  const id = useId()
  const initial = { status: azure ? "all" : "open", search: "", type: "" }
  const [chosen, setChosen] = useState<View>({
    status: view?.status && Object.hasOwn(statuses, view.status) ? view.status : initial.status,
    search: view?.search ?? "", type: view?.type && Object.hasOwn(types, view.type) ? view.type : "",
  })
  // A linked request shows whatever the filter is, until somebody filters.
  const [filtered, setFiltered] = useState(chosen.status !== initial.status || Boolean(chosen.search || chosen.type))
  function show(change: Partial<View>) {
    const next = { ...chosen, ...change }
    setChosen(next)
    setFiltered(true)
    view?.keep({ ...next, status: next.status === initial.status ? "" : next.status })
  }
  const linked = actions.find(row => row.id === requestId)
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
  const needle = chosen.search.trim().toLowerCase()
  const matching = actions.filter(row => (!chosen.type || row.actionType === chosen.type) &&
    (!needle || [row.customerName, title(row), actionText(row), creator(row), row.partnerCenterSubscriptionId,
      row.targetOfferId, row.targetSkuId, row.confirmationNote, row.decisionNote].join(" ").toLowerCase().includes(needle)))
  const inStatus = (row: RequestItem, key: string) => key === "all" || (key === "open" ? isOpen(row) : status(row) === key)
  const counts = Object.fromEntries(Object.keys(statuses).map(key => [key, matching.filter(row => inStatus(row, key)).length]))
  const rows = matching.filter(row => inStatus(row, chosen.status))
  if (linked && !filtered && !rows.includes(linked)) rows.push(linked)
  const showActions = rows.some(row => row.canCancel || row.canDecide || row.canComplete)

  // One change per customer at a time, so a slow answer never puts an older list over a newer decision.
  const held = new Set(actions.filter(row => busy.includes(row.id)).map(row => row.customerId))

  function ask(row: RequestItem, decision: Decision) {
    setNote("")
    setDialog({ row, decision })
  }

  // The list refreshes behind an open dialog. A decision counts only for the request the person read.
  if (dialog && !busy.includes(dialog.row.id)) {
    if (!stillOpen(actions, dialog.row, dialog.decision)) {
      setDialog(null)
      setNotice({ message: "This request changed. Nothing was saved. Check its status before trying again.", error: true })
    }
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

  // The row offers the next step only. The details offer all of them.
  function buttons(row: RequestItem, close?: () => void) {
    if (busy.includes(row.id)) return <span role="status">Saving request...</span>
    const disabled = held.has(row.customerId)
    const open = (decision: Decision) => { close?.(); ask(row, decision) }
    return <>
      {row.canCancel && (close || !(row.canDecide || row.canComplete)) && <Button size="sm" variant="outline" disabled={disabled} onClick={() => open("cancel")}>Withdraw...</Button>}
      {row.canDecide && <><Button size="sm" variant="outline" disabled={disabled} onClick={() => open("reject")}>Reject...</Button>
        <Button size="sm" disabled={disabled} onClick={() => { close?.(); void change(row, "approve") }}>Approve</Button></>}
      {row.canComplete && <Button size="sm" disabled={disabled} onClick={() => open("complete")}>Mark completed...</Button>}
    </>
  }

  const columns: Column<RequestItem>[] = [
    { key: "request", label: "Request", width: 230, min: 170, max: 600, text: title },
    ...(allCustomers ? [{ key: "customer", label: "Customer", width: 150, min: 110, max: 420, text: (row: RequestItem) => row.customerName ?? "Unknown customer",
      cell: (row: RequestItem) => <Match text={row.customerName ?? "Unknown customer"} query={chosen.search} /> }] : []),
    { key: "status", label: "Status", width: 160, min: 120, max: 300, text: row => labels[status(row)] || "Unknown",
      cell: row => {
        const key = status(row)
        return <Badge variant="outline" className={key === "pending_approval" ? "license-pill warning" : key === "executed" ? "license-pill success"
          : key === "rejected" || key === "failed" ? "license-pill danger" : key === "approved" ? "license-pill info" : "license-pill neutral"}>{labels[key] || "Unknown"}</Badge>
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

  return <div className="license-requests-stack license-console-page" id="requests">
    <section aria-labelledby={id}>
      {azure ? <div className="license-requests-heading"><h2 id={id}>Requests</h2></div> : <h2 className="sr-only" id={id}>Submitted requests</h2>}
      {requestId && !linked && <p role="status">This request is no longer available. Check the list below.</p>}
      {notice && <div role={notice.error ? "alert" : "status"} className={notice.error ? "notice-banner notice-banner-error" : "notice-banner notice-banner-success"}>{notice.message}</div>}
      <InventoryTable noun="requests" label={azure ? "Azure requests" : "Submitted requests"}
        storageKey={`styrimp:inventory:requests${allCustomers ? "-all" : azure ? "-azure" : ""}:${userId}`}
        rows={rows} columns={columns} defaults={{ keys: kept, widths: {}, height: 56 }}
        initialSort={{ key: "updated", descending: true }} opened={filtered ? undefined : linked?.id}
        search={chosen.search} onSearch={search => show({ search })} placeholder={allCustomers ? "Customer, item or person" : "Item, person or note"}
        category={{ label: "Request status", options: statuses, counts, value: chosen.status, initial: initial.status, change: status => show({ status }) }}
        filters={[{ label: "Request type", value: chosen.type, change: type => show({ type }),
          options: { "": "All request types", ...Object.fromEntries(Object.entries(types).filter(([key]) => present.has(key) || key === chosen.type)) } }]}
        clear={() => show(initial)}
        empty={<div className="empty-panel" role="status">{!actions.length
          ? (azure ? "No Azure requests yet. Submitted requests will appear here." : "No requests yet. License and Azure requests will appear here.")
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
