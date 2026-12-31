"use client"

import { createPortal } from "react-dom"
import type { useRequestPages } from "./useRequestPages"
import { useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from "react"
import { Button } from "@/components/ui/button"
import { Badge } from "@/components/ui/badge"
import { useServerNow } from "@/lib/server-clock"
import { rowSubjects } from "@/lib/inventory-table"
import { InventoryTable, CopyValue, type Column } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
import { useBusy } from "@/lib/busy"
import { awaitsApproval, isApprovedRequest } from "@/lib/dashboard-data"
import { estimateText, noSaving, type RequestEstimate } from "@/lib/request-prices"
import { formatDateTime } from "@/lib/datetime"
import { renewalDay, renewalNextStep, renewalStateLabels, renewalTone, verificationLabel } from "@/lib/renewal-requests"
import type { LicenseCommerceActionSummary } from "@/types/customers"
import { findCatalogOfferByAction } from "./catalog"
import { belowAssignedWarning, readSeatFields, seatFacts, seatFields, type SeatFields } from "@/lib/assigned-seats"
import AssignedSeatsFields from "./AssignedSeatsFields"
import { ProductMark } from "./ProductMark"
import RequestDialog from "./RequestDialog"
import styles from "./Requests.module.css"

export type RequestSender = (path: string, init?: RequestInit) => Promise<Response>
export type RequestItem = LicenseCommerceActionSummary & { customerName?: string }
export type View = { status: string; search: string; type: string }
type Props = {
  userId: string
  audience: "admin" | "customer"
  requestId?: string | null
  onChange?: () => void
  allCustomers?: boolean
  exportTarget?: HTMLDivElement | null
  server: ReturnType<typeof useRequestPages>
  azure?: boolean
  view: View
  onView: (view: View) => void
  embedded?: boolean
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
  reopen: { label: "Reopen request", result: "Request reopened. No email was sent." },
  reject: { label: "Reject request", result: "Request rejected." },
  complete: { label: "Mark completed", result: "Request marked as completed." },
  cancel: { label: "Withdraw request", result: "Request withdrawn." },
  delete: { label: "Delete request", result: "Request deleted." },
}
type Decision = keyof typeof decisions
const visibleLabel = "Partner Center already shows this change"
const incomplete = "Could not complete"
const decisionText = (row: RequestItem, decision: Decision) => decision === "reject" && row.canReportIncomplete
  ? { label: incomplete, result: "Request closed. The customer can see the reason in Orders." }
  : row.renewal && !row.alreadyVisible && decision === "complete"
  ? { label: "Mark as scheduled", result: "Request marked as scheduled." } : decisions[decision]
const date = formatDateTime
const status = (row: RequestItem) => awaitsApproval(row) ? "pending_approval" : isApprovedRequest(row) ? "approved" : row.status
const isOpen = (row: RequestItem) => awaitsApproval(row) || isApprovedRequest(row)
/** The status the person reads. A request at renewal has its own states. */
const stateLabel = (row: RequestItem, wording: Record<string, string>) => row.couldNotComplete ? incomplete
  : row.renewal ? renewalStateLabels[row.renewal.state] ?? "Unknown"
  : row.alreadyVisible && row.status === "approved" ? "Approved" : wording[status(row)] || "Unknown"
const timing = (row: RequestItem) => row.renewal ? `At renewal, ${renewalDay(row.renewal.date)}` : null
const checkNeeded = (row: RequestItem) => row.renewal?.state === "needs_review"
/** Rejecting stays possible while the details are in doubt. Approving does not. */
const approvable = (row: RequestItem) => row.renewal?.state !== "needs_review" && row.renewal?.state !== "unconfirmed"
/** A rejection always says why. A request that needs a check is only scheduled with a note on what was checked. */
const needsNote = (row: RequestItem, decision: Decision) => decision === "reject" || decision === "reopen" || (decision === "complete" && (checkNeeded(row) || row.renewal?.confirmCancellation === true))
const creator = (row: RequestItem) => row.createdByDisplayName || row.createdByEmail || "Not recorded"
const terms: Record<string, string> = { P1M: "1 month", P1Y: "1 year", P3Y: "3 years" }

const amount = (row: RequestItem) => row.expectedTotal != null ? `${row.expectedTotal} total`
  : row.requestedQuantity != null ? String(row.requestedQuantity)
  : row.requestedSeatDelta ? `${row.requestedSeatDelta > 0 ? "+" : ""}${row.requestedSeatDelta}` : ""

export function requestView(view?: Partial<Record<keyof View, string | null>>, initial = "open"): View {
  return {
    status: view?.status && Object.hasOwn(statuses, view.status) ? view.status : initial,
    search: view?.search?.slice(0, 256) ?? "", type: view?.type && Object.hasOwn(types, view.type) ? view.type : "",
  }
}

const cancellationAdvice = "Set the end of term to Cancel in Partner Center. Switching off auto-renew alone is not enough. Eligible subscriptions can move to a paid extended term."

function priceable(row: RequestItem) {
  return !row.azureSubscription && !row.renewal && (row.actionType === "buy" || row.actionType === "change_quantity")
}

type EstimateProps = { row: RequestItem; send: RequestSender }

// Information only. Approval never waits for it.
function Estimate({ row, send }: EstimateProps) {
  const [lines, setLines] = useState<string[]>()
  const path = `/api/v1/admin/billing/customers/${encodeURIComponent(row.customerId)}/requests/${encodeURIComponent(row.id)}/estimate`
  const addition = row.actionType === "change_quantity"
  useEffect(() => {
    const controller = new AbortController()
    async function read() {
      try {
        const response = await send(path, { cache: "no-store", signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]) })
        if (!response.ok) throw new Error()
        const data = await response.json() as RequestEstimate
        const result = estimateText(data, addition)
        if (!controller.signal.aborted) setLines(result)
      } catch {
        if (!controller.signal.aborted) setLines(["Could not load the estimate. Reopen the request to try again."])
      }
    }
    void read()
    return () => controller.abort()
  }, [path, addition, send])
  return <span role="status">{lines?.join("\n") ?? "Checking today’s price..."}</span>
}

function Details({ row, admin, send }: EstimateProps & { admin: boolean }) {
  const state = status(row)
  const visible = admin && isApprovedRequest(row) && row.alreadyVisible
  const check = admin && row.status === "executed" ? row.verification : undefined
  const decision = row.status === "executed" ? row.executedAt ?? row.decidedAt : row.decidedAt
  const latest = row.reopened ? "Reopened" : row.couldNotComplete ? incomplete : visible ? "Approved" : labels[row.status] ?? (row.status === "renewal_approved" && "Approved")
  const facts: [label: string, value: ReactNode, copy?: boolean][] = [
    ["Customer", admin && row.customerName], ["Status", stateLabel(row, admin ? labels : customerLabels)], ["When", timing(row)], ["Quantity", amount(row)],
    ["Estimated today", admin && isOpen(row) && !row.azureSubscription && (priceable(row)
      ? <Estimate key={`${row.customerId}:${row.id}:${row.updatedAt}:${row.alreadyVisible?.readAt ?? ""}`} row={row} send={send} />
      : (row.renewal || row.actionType === "cancel") && noSaving)],
    ["Partner Center check", visible ? visibleLabel : check && verificationLabel(row, admin)],
    ["Confirmation", !admin && verificationLabel(row, admin)],
    ["Expected seats", check?.expectedTotal ?? row.expectedTotal],
    ...(admin && row.seatEvidence ? seatFacts(row.seatEvidence) : []),
    ["Observed", visible ? visible.observed : check?.observed],
    ["Checked", visible ? date(visible.readAt) : check?.readAt && date(check.readAt)],
    ["Reason for check", row.renewal?.reviewReason], ["Seats at request", row.renewal && String(row.renewal.seats)],
    ["Requested by", creator(row)], ["Requested", date(row.createdAt)], ["Updated", (admin || !decision && row.updatedAt !== row.createdAt) && date(row.updatedAt)],
    ["Subscription ID", row.partnerCenterSubscriptionId, true], ["Offer ID", row.targetOfferId, true], ["SKU", row.targetSkuId, true],
    ["Term", row.termDuration && terms[row.termDuration]], ["Billing plan", row.billingPlan],
    ["Offer check", admin && row.offerChecked === false && "The catalogue was unavailable. Check the offer before ordering."],
    ["Request note", row.confirmationNote], ["Decision", admin && row.decidedAt && latest],
    ["Decided by", row.decidedByDisplayName], [admin || row.couldNotComplete ? "Decision date" : row.reopened ? "Reopened" : isApprovedRequest(row) ? "Approved" : customerLabels[state] ?? "Decision", decision && date(decision)],
    ["Outcome", !admin && row.couldNotComplete && "Your partner could not complete your approved request."],
    [row.status === "rejected" ? "Reason" : "Decision note", row.decisionNote],
    ["Failure reason", row.status === "failed" && row.failureReason],
    ["Cancellation", admin && !visible && row.renewal && row.actionType === "cancel" && !row.renewal.confirmCancellation && isOpen(row) && cancellationAdvice],
    ["Next step", row.couldNotComplete ? !admin && "Check the reason before submitting another request." : visible ? "Check the change, then choose Mark completed." : check ? check.waitingForSync ? "Waiting for the next license sync." : check.reason :
      row.renewal ? renewalNextStep({ state: row.renewal.state, status: row.status, admin, canComplete: row.canComplete, confirmCancellation: row.renewal.confirmCancellation }) : !admin && (nextSteps[state] ?? "Contact your partner for an update.")],
  ]
  return facts.map(([label, value, copy]) => value ? <div key={label}><span>{label}</span><span className={styles.value}>{value}</span>
    {copy && <CopyValue label={label} value={String(value)} />}
  </div> : null)
}

/** Whether the request is still the one the person decided on, and the decision is still allowed. */
export function stillOpen(actions: RequestItem[], read: RequestItem, decision: Decision) {
  const row = actions.find(item => item.id === read.id && item.customerId === read.customerId)
  if (!row || row.status !== read.status || row.updatedAt !== read.updatedAt || row.alreadyVisible?.observed !== read.alreadyVisible?.observed) return false
  return Boolean({ approve: row.canDecide && awaitsApproval(row), reopen: row.canReopen, reject: row.canReportIncomplete || row.canDecide, complete: row.canComplete, cancel: row.canCancel, delete: row.canDelete }[decision])
}

/** The row an open dialog must show instead, when what it displays was replaced without changing the request. */
export function replacedRow(actions: RequestItem[], read: RequestItem) {
  const row = actions.find(item => item.id === read.id && item.customerId === read.customerId)
  const shown = (item: RequestItem) => JSON.stringify([item.alreadyVisible?.readAt, item.seatEvidence?.assigned?.enteredAt, item.seatEvidence?.belowAssigned])
  return row && shown(row) !== shown(read) ? row : null
}

const scrollKeys = new Set(["PageUp", "PageDown", "Home", "End", "ArrowUp", "ArrowDown", " "])

export default function RequestsTable({ userId, audience, requestId, allCustomers, onChange, azure, view: chosen, onView, embedded, server, exportTarget, send = fetch }: Props) {
  const id = useId()
  const origin = useRef<number>(-1)
  const section = useRef<HTMLElement>(null)
  // The position and focus to give back once the refreshed rows are in the page. Applied in the commit, never on a timer.
  const restore = useRef<{ position: number; index: number; address: string; keep: () => boolean; stop: () => void } | null>(null)
  const listening = useRef(new Set<() => void>())
  useEffect(() => { const all = listening.current; return () => all.forEach(stop => stop()) }, [])
  const [restored, setRestored] = useState(0)
  const initial = { status: embedded ? "all" : "open", search: "", type: "" }
  const { items, counts } = server
  const expiry = (row: RequestItem) => Date.parse(row.alreadyVisible!.readAt) + 48 * 60 * 60 * 1000
  // Expire the advice even while a refresh is waiting for the network.
  const now = useServerNow(server.serverTime, [...items, ...(server.linked ? [server.linked] : [])].filter(row => row.alreadyVisible).map(expiry), 60_000)
  const current = (row: RequestItem) => row.alreadyVisible && (server.stale || !(expiry(row) > now))
    ? { ...row, alreadyVisible: undefined } : row
  const rows = items.map(current)
  const [filtered, setFiltered] = useState(false)
  function show(change: Partial<View>) {
    const next = { ...chosen, ...change }
    onView(next)
    setFiltered(true)
  }
  const linked = rows.find(row => row.id === requestId) ?? (server.linked && current(server.linked))
  const available = linked && !rows.includes(linked) ? [...rows, linked] : rows
  const [busy, setBusy] = useState<string[]>([])
  useBusy(busy.length > 0)
  const [dialog, setDialog] = useState<{ row: RequestItem; decision: Decision } | null>(null)
  const [note, setNote] = useState("")
  const [seats, setSeats] = useState<{ row: RequestItem; remove: boolean; fields: SeatFields } | null>(null)
  const [notice, setNotice] = useState<{ message: string; error?: boolean } | null>(null)
  const admin = audience === "admin"
  const wording = admin ? labels : customerLabels
  // Approved requests at renewal are not orders, so the category says Approved. Azure has no renewals and keeps the order wording.
  const combined = { ...statuses, ...(azure ? {} : { approved: "Approved" }) }
  const categories = admin ? combined : { ...combined, pending_approval: "Waiting for approval", ...(azure ? { approved: "Awaiting order" } : {}) }
  const title = (row: RequestItem) => {
    if (row.actionType === "azure_plan_create") return "Azure plan"
    if (row.actionType === "azure_subscription_create" || row.azureSubscription)
      return row.targetAzureSubscriptionName || row.partnerCenterSubscriptionId || "Azure subscription"
    return row.productTitle || (!allCustomers && findCatalogOfferByAction(row)?.title) ||
      row.targetSkuId || row.targetOfferId || row.partnerCenterSubscriptionId || "Subscription"
  }
  const subject = rowSubjects(rows, row => allCustomers && row.customerName ? `${title(row)} for ${row.customerName}` : title(row))
  const actionText = (row: RequestItem) => types[row.actionType] || "Subscription request"
  const needle = chosen.search.trim().toLowerCase()
  const showActions = allCustomers || server.hasActions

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
  if (dialog && (server.denied || !busy.includes(dialog.row.id))) {
    if (!stillOpen(available, dialog.row, dialog.decision)) {
      setDialog(null)
      setNotice({ message: "This request changed. Nothing was saved. Check its status before trying again.", error: true })
    } else {
      const latest = replacedRow(available, dialog.row)
      if (latest) setDialog({ ...dialog, row: latest })
    }
  }

  async function change(row: RequestItem, decision: Decision) {
    const path = `/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(row.customerId)}/${azure ? "azure" : "licenses"}/actions`
    const item = `${path}/${encodeURIComponent(row.id)}`
    if (decision === "approve") rememberRow(row)
    const index = origin.current
    const position = window.scrollY
    const address = window.location.search
    // Chrome would otherwise follow the moved row to the top of the new sort while the list changes.
    if (section.current) section.current.style.overflowAnchor = "none"
    // A person who scrolls while the change is saved keeps the place they chose.
    let scrolled = false
    const input = (event: Event) => { if (event.type !== "keydown" || scrollKeys.has((event as KeyboardEvent).key)) scrolled = true }
    const inputs = ["wheel", "touchmove", "pointerdown", "keydown"]
    for (const name of inputs) window.addEventListener(name, input, { passive: true })
    const stop = () => { for (const name of inputs) window.removeEventListener(name, input); listening.current.delete(stop) }
    listening.current.add(stop)
    let refreshed = false
    setBusy(current => [...current, row.id])
    setNotice(null)
    try {
      const response = decision === "delete" ? await send(item, { method: "DELETE" })
        : !admin ? await send(`${item}/cancel`, { method: "POST" })
        : await send(`${item}/decision`, { method: "POST", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ decision, expectedUpdatedAt: row.updatedAt, hintReadAt: decision === "complete" ? row.alreadyVisible?.readAt : undefined,
            note: decision === "complete" || needsNote(row, decision) ? note.trim() || null : null }) })
      const data = await response.json().catch(() => null)
      if (response.status === 409 || response.status === 404) {
        onChange?.()
        refreshed = true
        await server.refresh()
        setNotice({ message: response.status === 409 && decision === "reopen" && data?.message
          ? data.message : "This request changed. Check its current status before trying again.", error: true })
      } else if (!response.ok) {
        setNotice({ message: data?.message || "The change could not be saved. Check the request and try again.", error: true })
        return
      } else {
        if (data?.id !== row.id || (decision !== "delete" && (data.customerId !== row.customerId || !data.status))) throw new Error()
        onChange?.()
        refreshed = true
        await server.refresh()
        setNotice({ message: decisionText(row, decision).result })
      }
      window.dispatchEvent(new Event("requests-changed"))
    } catch {
      setNotice({ message: "The change could not be confirmed. Reload the list before trying again.", error: true })
    } finally {
      setDialog(current => current?.row.id === row.id ? null : current)
      setBusy(current => current.filter(key => key !== row.id))
      // The action button is gone in every case, so the focus always comes back. The place on the page
      // comes back only when the list was read again and may have moved.
      restore.current?.stop()
      restore.current = { position, index, address, keep: () => refreshed && !scrolled, stop }
      setRestored(count => count + 1)
    }
  }

  function askSeats(row: RequestItem, remove: boolean) {
    setSeats({ row, remove, fields: seatFields(row.seatEvidence!) })
  }

  // The server refuses a change to an entry somebody else has replaced since the person read it.
  async function saveSeats({ row, remove, fields }: NonNullable<typeof seats>) {
    const reading = remove ? null : readSeatFields(fields, now).reading
    setBusy(current => [...current, row.id])
    setNotice(null)
    try {
      const response = await send(`/api/v1/admin/customers/${encodeURIComponent(row.customerId)}/licenses/actions/${encodeURIComponent(row.id)}/assigned-seats`, {
        method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ assignedSeats: reading?.assignedSeats ?? null, readAt: reading?.readAt ?? null,
          expectedEnteredAt: row.seatEvidence?.assigned?.enteredAt ?? null }) })
      const data = await response.json().catch(() => null)
      if (response.ok && data?.id !== row.id) throw new Error()
      if (response.ok || response.status === 409 || response.status === 404) await server.refresh()
      setNotice(response.ok ? { message: remove ? "Assigned seats removed." : "Assigned seats saved." }
        : { message: data?.message || "The assigned seats could not be saved. Check the request and try again.", error: true })
    } catch {
      setNotice({ message: "The change could not be confirmed. Reload the list before trying again.", error: true })
    } finally {
      setSeats(null)
      setBusy(current => current.filter(key => key !== row.id))
    }
  }

  // Runs in the commit that holds the refreshed rows (the refresh was started before this update, so both land together).
  useLayoutEffect(() => {
    const pending = restore.current
    if (!pending || server.loading) return
    restore.current = null
    pending.stop()
    if (section.current) section.current.style.overflowAnchor = ""
    if (pending.address !== window.location.search) return
    // Keep the decision position and focus the row that took its place when the action disappeared.
    if (document.activeElement !== document.body && !document.activeElement?.matches("tbody button[aria-haspopup=dialog]")) return
    if (pending.keep()) window.scrollTo({ top: pending.position, behavior: "instant" })
    const entry = (n: number) => section.current?.querySelector<HTMLButtonElement>(`tbody tr[aria-rowindex="${n + 2}"] [aria-haspopup=dialog]`)
    const target = entry(pending.index) ?? entry(pending.index - 1) ?? section.current?.querySelector<HTMLButtonElement>("button[aria-pressed=true]")
    target?.focus({ preventScroll: true })
  }, [restored, items, server.loading])

  // The row offers the next step only. The details offer all of them.
  function buttons(row: RequestItem, close?: () => void, position?: number) {
    if (busy.includes(row.id)) return <span role="status">Saving request...</span>
    const name = subject(row, position)
    const disabled = held.has(row.customerId)
    const open = (decision: Decision) => { close?.(); ask(row, decision) }
    return <>
      {row.canCancel && (close || !(row.canDecide || row.canComplete || row.canReportIncomplete)) && <Button size="sm" variant="outline" aria-label={`Withdraw... ${name}`} disabled={disabled} onClick={() => open("cancel")}>Withdraw...</Button>}
      {admin && row.canReopen && <Button size="sm" variant="outline" aria-label={`Reopen request... for ${name}`}
        disabled={disabled} onClick={() => open("reopen")}>Reopen request...</Button>}
      {admin && row.canReportIncomplete && <Button size="sm" variant="outline" aria-label={`Could not complete... request for ${name}`}
        disabled={disabled} onClick={() => open("reject")}>Could not complete...</Button>}
      {row.canDecide && !row.canReportIncomplete && <><Button size="sm" variant="outline" aria-label={`Reject... ${name}`} disabled={disabled} onClick={() => open("reject")}>Reject...</Button>
        {awaitsApproval(row) && approvable(row) && <Button size="sm" variant={close ? "default" : "outline"} aria-label={`Approve ${name}`} disabled={disabled} onClick={() => { close?.(); void change(row, "approve") }}>Approve</Button>}</>}
      {row.canComplete && <Button size="sm" variant={close ? "default" : "outline"} aria-label={`${decisionText(row, "complete").label}... ${name}`} disabled={disabled} onClick={() => open("complete")}>{decisionText(row, "complete").label}...</Button>}
    </>
  }

  const columns: Column<RequestItem>[] = [
    { key: "request", label: "Request", width: 230, min: 170, max: 600, text: title },
    ...(allCustomers ? [{ key: "customer", label: "Customer", width: 150, min: 110, max: 420, text: (row: RequestItem) => row.customerName ?? "Unknown customer",
      cell: (row: RequestItem) => <Match text={row.customerName ?? "Unknown customer"} query={chosen.search} /> }] : []),
    { key: "status", label: "Status", width: 160, min: 120, max: 300, text: row => stateLabel(row, wording),
      cell: row => {
        const key = status(row)
        const tone = row.couldNotComplete ? "danger" : row.renewal ? renewalTone(row.renewal.state) : key === "pending_approval" ? "warning" : key === "executed" ? "success"
          : key === "rejected" || key === "failed" ? "danger" : key === "approved" ? "info" : "neutral"
        const check = verificationLabel(row, admin)
        const checkTone = admin && row.verification?.state === "differs" ? "danger" : admin && row.verification?.state !== "confirmed" ? "warning" : "success"
        return <><Badge variant="outline" className={`license-pill ${tone}`}>{stateLabel(row, wording)}</Badge>
          {row.reopened && <small>Reopened</small>}
          {admin && isApprovedRequest(row) && row.alreadyVisible && <small><Badge variant="outline" className="license-pill info"
            title={visibleLabel}>Already visible</Badge></small>}
          {check && <small><Badge variant="outline" className={`license-pill ${checkTone}`}>{check}</Badge></small>}
          {admin && isOpen(row) && row.seatEvidence?.belowAssigned && <small><Badge variant="outline" className="license-pill warning"
            title={belowAssignedWarning}>Below assigned seats</Badge></small>}</>
      } },
    { key: "renewalDate", label: "Renewal date", width: 130, min: 110, max: 300, text: row => row.renewal ? renewalDay(row.renewal.date) : "", sort: row => row.renewal?.date ?? null },
    { key: "quantity", label: "Quantity", width: 90, min: 80, max: 200, text: amount, sort: row => row.requestedQuantity ?? row.requestedSeatDelta },
    { key: "creator", label: "Requested by", width: 160, min: 110, max: 420, text: creator, cell: row => <Match text={creator(row)} query={chosen.search} /> },
    { key: "updated", label: "Updated", width: 140, min: 110, max: 300, text: row => date(row.updatedAt), sort: row => Date.parse(row.updatedAt) },
    { key: "created", label: "Requested", width: 140, min: 110, max: 300, text: row => date(row.createdAt), sort: row => Date.parse(row.createdAt) },
    { key: "actions", label: "Actions", width: 196, min: 130, max: 420, sortable: false, text: row => row.canReopen ? "Reopen request" : row.canReportIncomplete ? incomplete : row.alreadyVisible && row.canComplete ? "Mark completed" : row.canDecide ? "Approve or reject" : row.canComplete ? row.renewal ? "Schedule" : "Order" : row.canCancel ? "Withdraw" : "",
      cell: (row, position) => row.canCancel || row.canDecide || row.canComplete || row.canReopen || row.canReportIncomplete ? <div className={styles.actions}>{buttons(row, undefined, position)}</div> : "—" },
  ]
  const kept = ["request", ...(allCustomers ? ["customer"] : []), "status", ...(azure || allCustomers ? [] : ["quantity"]),
    ...(showActions ? ["actions"] : ["creator"]), "updated"]

  return <div className={`license-requests-stack license-console-page ${styles.requests}`} id="requests">
    <section ref={section} aria-labelledby={id}>
      {embedded ? <div className="license-requests-heading"><h2 id={id}>Requests</h2></div> : <h2 className="sr-only" id={id}>Submitted requests</h2>}
      {requestId && !filtered && !linked && !server.loading && !server.failure && <p role="status">This request is no longer available. Check the list below.</p>}
      {notice && <div role={notice.error ? "alert" : "status"} className={notice.error ? "notice-banner notice-banner-error" : "notice-banner notice-banner-success"}>{notice.message}</div>}
      <InventoryTable selectable={false} noun="requests" label={azure ? "Azure requests" : "Submitted requests"}
        storageKey={`styrimp:inventory:requests${allCustomers ? "-all" : azure ? "-azure" : ""}:${userId}`}
        server={{ ...server, exportControl: keys => exportTarget && createPortal(<div className={styles.export}>
          {server.exportError && <span role="alert">{server.exportError}</span>}
          <Button variant="outline" disabled={server.loading || server.exporting || !server.total || server.total > 10000}
            onClick={() => void server.download(keys)}>{server.exporting ? "Exporting requests..." : `Export all matching (${server.total})`}</Button>
          <span>{server.total > 10000 ? "Narrow the filters to 10,000 requests or fewer." : "CSV with chosen columns · Limit 10,000"}</span>
        </div>, exportTarget) }}
        order={server.order} total={server.counts.all != null ? server.total : undefined}
        rows={rows} detailRows={available} columns={columns} defaults={{ keys: kept, widths: {}, height: 56 }}
        initialSort={{ key: "updated", descending: true }} opened={filtered ? undefined : linked?.id}
        search={chosen.search} onSearch={search => show({ search: search.slice(0, 256) })} placeholder={allCustomers ? "Search requests" : "Item, person or note"}
        category={{ label: "Request status", options: categories, counts, value: chosen.status, initial: initial.status, change: status => show({ status }) }}
        filters={[{ label: "Request type", value: chosen.type, change: type => show({ type }),
          options: { "": "All request types", ...Object.fromEntries(Object.entries(types)
            .filter(([key]) => !server.types || server.types.includes(key) || key === chosen.type)) } }]}
        clear={() => show(initial)}
        empty={<div className="empty-panel" role="status">{!(counts.all || needle || chosen.type)
          ? (azure ? "No Azure requests yet. Submitted requests will appear here." : "No requests yet. Submitted requests will appear here.")
          : !needle && !chosen.type && chosen.status === "open" ? <>No open requests. <Button variant="outline" onClick={() => show({ status: "all" })}>Show all requests</Button></>
          : "No requests match. Try another status or clear the filters."}</div>}
        identity={row => ({
          icon: <ProductMark title={row.actionType.startsWith("azure_") || row.azureSubscription ? "Azure" : title(row)} />,
          secondary: <>{actionText(row)}{timing(row) && ` · ${timing(row)}`}{amount(row) && ` · ${amount(row)}`}{admin && isOpen(row) && row.offerChecked === false && " · Offer not checked"}</>,
        })}
        details={row => <><div><span>Type</span>{actionText(row)}</div><Details row={row} admin={admin} send={send} />
          {admin && row.seatEvidence?.canEdit && <div className={styles.actions}>
            <Button size="sm" variant="outline" disabled={held.has(row.customerId)} onClick={() => askSeats(row, false)}>
              {row.seatEvidence.assigned ? "Correct assigned seats..." : "Enter assigned seats..."}</Button>
            {row.seatEvidence.assigned && <Button size="sm" variant="outline" disabled={held.has(row.customerId)} onClick={() => askSeats(row, true)}>Remove assigned seats...</Button>}
          </div>}
          {row.canDelete && <Button size="sm" variant="outline" className={styles.remove} disabled={held.has(row.customerId)} onClick={() => ask(row, "delete")}>Delete request...</Button>}</>}
        actions={buttons} />
      {dialog && <RequestDialog title={decisionText(dialog.row, dialog.decision).label} submit={decisionText(dialog.row, dialog.decision).label}
        onClose={() => setDialog(null)} onSubmit={() => void change(dialog.row, dialog.decision)} busy={busy.includes(dialog.row.id)}
        disabled={held.has(dialog.row.customerId) || (needsNote(dialog.row, dialog.decision) && !note.trim())} destructive={dialog.decision === "delete" || dialog.decision === "reject"}>
        <p>{dialog.row.customerName && <>{dialog.row.customerName} · </>}<strong>{title(dialog.row)}</strong> · {actionText(dialog.row)}{timing(dialog.row) && <> · {timing(dialog.row)}</>}</p>
        {admin && dialog.row.alreadyVisible && dialog.decision === "complete" && <p>{visibleLabel}. {dialog.row.alreadyVisible.observed} · {date(dialog.row.alreadyVisible.readAt)}</p>}
        {admin && !dialog.row.alreadyVisible && dialog.row.renewal && dialog.row.actionType === "cancel" && !dialog.row.renewal.confirmCancellation && dialog.decision === "complete" && <p>{cancellationAdvice}</p>}
        {!dialog.row.alreadyVisible && dialog.row.renewal && dialog.decision === "complete" && <p>{checkNeeded(dialog.row)
          ? "The subscription no longer matches this request. Check it in Partner Center first. Say in the note what you checked and scheduled."
          : dialog.row.renewal.confirmCancellation ? "Auto-renew is off. Check that the end of term is set to Cancel in Partner Center and confirm it in the note."
          : `Confirm that you scheduled this change in Partner Center for ${renewalDay(dialog.row.renewal.date)}. STYRIMP changes nothing at Microsoft.`}</p>}
        {admin && dialog.decision === "complete" && dialog.row.seatEvidence?.belowAssigned && <p>{belowAssignedWarning}</p>}
        {dialog.decision === "complete" && dialog.row.expectedTotal != null && <p>Check that the subscription has {dialog.row.expectedTotal} seats in total. Do not apply the seat change twice.</p>}
        {dialog.decision === "reopen" && dialog.row.actionType === "buy" && <p>First check in Partner Center that this order does not already exist. STYRIMP cannot verify purchases.</p>}
        {dialog.decision === "reopen" && <p>This returns the request to Approved. Nothing changes at Microsoft and no email is sent. Check the current {dialog.row.actionType === "buy" ? "offer and price" : "subscription"} before taking further action.</p>}
        {dialog.decision === "reject" && dialog.row.canReportIncomplete && <p>This closes the approved request. Explain what prevented completion and what the customer can do next.</p>}
        {dialog.decision === "delete" ? <p>This permanently removes the request and its notifications. The audit record will remain.</p>
          : dialog.decision === "cancel" ? <p>{admin && "Check in Partner Center first. Withdrawing does not undo an order. "}Withdraw this request? Its history will remain visible.</p>
          : <label><span className="field-label">{dialog.decision === "reopen" ? "Reason for reopening"
            : dialog.decision === "reject" ? dialog.row.canReportIncomplete ? "Reason the request could not be completed" : "Reason for rejection"
            : dialog.row.renewal ? needsNote(dialog.row, dialog.decision) ? "Note on the check" : "Note (optional)" : "Order reference or note (optional)"}</span>
            <textarea className="ui-textarea" value={note} onChange={event => setNote(event.target.value)} required={needsNote(dialog.row, dialog.decision)} maxLength={500} autoFocus />
            <span className="field-helper-text">Visible to the customer. Up to 500 characters.</span>
          </label>}
      </RequestDialog>}
      {seats && <RequestDialog title={seats.remove ? "Remove assigned seats" : "Assigned seats"} submit={seats.remove ? "Remove assigned seats" : "Save assigned seats"}
        onClose={() => setSeats(null)} onSubmit={() => void saveSeats(seats)} busy={busy.includes(seats.row.id)}
        disabled={!seats.remove && !readSeatFields(seats.fields, now).reading}>
        <p>{seats.row.customerName && <>{seats.row.customerName} · </>}<strong>{title(seats.row)}</strong></p>
        {seats.remove ? <p>The request then shows the assigned seats as not known. The activity log keeps the entry.</p>
          : <AssignedSeatsFields label="Assigned seats" value={seats.fields} now={now} subscriptionId={seats.row.partnerCenterSubscriptionId}
            onChange={patch => setSeats(current => current && { ...current, fields: { ...current.fields, ...patch } })} />}
      </RequestDialog>}
    </section>
  </div>
}
