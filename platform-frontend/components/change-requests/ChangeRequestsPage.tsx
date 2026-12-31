"use client"

import { useCallback, useRef, useState, type ReactNode } from "react"
import { ClipboardList, ExternalLink } from "lucide-react"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { rowSubjects } from "@/lib/inventory-table"
import { InventoryTable, useRetryFocus, CopyValue, type Column } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
import RequestDialog from "@/components/licenses/RequestDialog"
import { keepInAddress } from "@/lib/address"
import { useBusy } from "@/lib/busy"
import { formatDateTime } from "@/lib/datetime"
import {
  sentMessage, textProblem, adminAction, impactOf, manualGuide, aboutOf, allChecked, changeView, creatorOf, customerStatusLabels, customerStatusTabs, emptyCounts,
  kindFilter, kinds, nextSteps, pageQuery, statusLabels, statusTabs, subjectOf, toolRoot, unchanged,
  type ChangeRequest, type ChangeStatus, type ManualSteps, type View,
} from "@/lib/change-requests"
import ImpactPreview from "./ImpactPreview"
import NewChangeRequest from "./NewChangeRequest"
import { useChangePages, type ChangeSender } from "./useChangePages"
import styles from "./ChangeRequests.module.css"

type Props = {
  userId: string
  audience: "admin" | "customer"
  /** The customer in view. Staff without one see every customer. */
  customerId?: string
  /** The customer's own people can send new requests. */
  canCreate?: boolean
  guides?: ManualSteps
  initial?: Partial<Record<keyof View, string | null>>
  send?: ChangeSender
}
type Decision = "reject" | "delete" | "withdraw"
const dialogs: Record<Decision, { title: string; done: string }> = {
  reject: { title: "Reject request", done: "Request rejected." },
  delete: { title: "Delete request", done: "Request deleted." },
  withdraw: { title: "Withdraw request", done: "Request withdrawn." },
}
const tone = (status: ChangeStatus) => status === "pending" ? "license-pill warning" : status === "completed" ? "license-pill success"
  : status === "rejected" ? "license-pill danger" : status === "approved" ? "license-pill info" : "license-pill neutral"

function Fact({ label, value, copy }: { label: string; value: ReactNode; copy?: string }) {
  return value ? <div><span>{label}</span><span className={styles.value}>{value}</span>{copy && <CopyValue label={label} value={copy} />}</div> : null
}

function Instructions({ guide }: { guide: NonNullable<ReturnType<typeof manualGuide>> }) {
  return <details className={styles.guide} open={guide.expanded}>
    <summary>Manual steps</summary>
    <div className={styles.instructions}>
      {!guide.expanded && <strong>For reference only. Make changes only on approved requests.</strong>}
      <span>Check the customer tenant first. This link may open a different tenant. {guide.expanded && "Review the checklist before making changes."}</span>
      <a className="summary-link" href={guide.centre.href} target="_blank" rel="noopener noreferrer">
        {guide.centre.label} <ExternalLink size={14} aria-hidden="true" />
      </a>
      <span><strong>Before</strong> {guide.before}</span>
      <span><strong>Go to</strong> {guide.path}</span>
      <div className={styles.inputs}>
        {guide.values.map(({ key, label, value }) => <Fact key={key} label={label} value={value} copy={value ?? undefined} />)}
      </div>
      <span><strong>Change</strong> {guide.change}</span>
      <span><strong>Verify</strong> {guide.verify}</span>
      <span><strong>Undo</strong> {guide.undo}</span>
    </div>
  </details>
}

export default function ChangeRequestsPage(props: Props) {
  const region = useRef<HTMLDivElement>(null)
  const [denied, setDenied] = useState(false)
  const send = props.send ?? fetch
  // Only a refused read replaces the page. A refused action keeps the page and says why where the action was taken.
  const read = useCallback<ChangeSender>(async (path, init) => {
    const response = await send(path, init)
    if (!init?.signal?.aborted && (response.status === 401 || response.status === 403)) {
      if (region.current?.contains(document.activeElement)) region.current.focus({ preventScroll: true })
      setDenied(true)
    }
    return response
  }, [send])
  // Unmount the whole view, including dialogs and drafts, when the list can no longer be read.
  return <div ref={region} role="region" aria-label="Change requests" tabIndex={-1}>
    {denied ? <div role="alert" className="notice-banner notice-banner-error">
      Access to change requests was refused. Check your sign-in and permissions.{" "}
      <Button variant="outline" onClick={() => { region.current?.focus(); setDenied(false) }}>Try again</Button>
    </div> : <RequestList {...props} send={send} read={read} />}
  </div>
}

function RequestList({ userId, audience, customerId, canCreate, guides, initial, send = fetch, read = send }: Props & { read?: ChangeSender }) {
  const admin = audience === "admin"
  const [view, setView] = useState(() => changeView(initial))
  const server = useChangePages(audience, view, customerId, read)
  const { surface, anchor, retry } = useRetryFocus(server)
  const rows = server.items
  const counts = server.counts ?? emptyCounts
  const [busy, setBusy] = useState<string[]>([])
  useBusy(busy.length > 0)
  const [dialog, setDialog] = useState<{ row: ChangeRequest; decision: Decision } | null>(null)
  const [reason, setReason] = useState("")
  const [ticked, setTicked] = useState<Record<string, string[]>>({})
  const [notice, setNotice] = useState<{ message: string; error?: boolean } | null>(null)
  const [creating, setCreating] = useState(false)
  // A conflict is explained with the request as the server has it now: null when it is gone, undefined when it could not be read.
  const [conflict, setConflict] = useState<{ row: ChangeRequest; now: ChangeRequest | null | undefined } | null>(null)
  const wording = admin ? statusLabels : customerStatusLabels
  const tabs = admin ? statusTabs : customerStatusTabs
  const filtered = Boolean(view.search.trim() || view.kind)

  function show(change: Partial<View>) {
    const next = { ...view, ...change }
    setView(next)
    keepInAddress({ ...next, status: next.status === "all" ? "" : next.status })
  }

  const conflictText = !conflict ? "" : conflict.now === null ? "This request was deleted in the meantime. Nothing was saved."
    : !conflict.now ? "This request changed in the meantime. Nothing was saved. Reload the list before you try again."
      : unchanged(conflict.row, conflict.now) ? "The change was refused. Check the request and try again."
        : `This request changed in the meantime and is now "${wording[conflict.now.status]}". Nothing was saved. Check it before you try again.`

  /** The request as it is now, also when the status filter hides it. */
  async function readNow(row: ChangeRequest) {
    try {
      let cursor = ""
      for (let page = 0; page < 5; page++) {
        const params = new URLSearchParams(pageQuery({ status: "all", search: row.subjectAddress, kind: row.kind }, admin ? row.customerId : undefined))
        if (cursor) params.set("cursor", cursor)
        const response = await send(`${toolRoot(audience, customerId)}?${params}`, { cache: "no-store" })
        if (!response.ok) return undefined
        const data = await response.json()
        const found = (data.items as ChangeRequest[]).find(item => item.id === row.id)
        if (found) return found
        cursor = data.nextCursor
        if (!cursor) return null
      }
    } catch {
      return undefined
    }
  }

  const mine = (row: ChangeRequest) => row.createdByUserId === userId
  async function run(row: ChangeRequest, action: "approve" | "reject" | "complete" | "delete" | "withdraw") {
    setBusy(list => [...list, row.id])
    setNotice(null)
    setConflict(null)
    try {
      const json = { "Content-Type": "application/json" }
      const response = action === "withdraw" ? await send(`${toolRoot("customer", row.customerId)}/${encodeURIComponent(row.id)}/withdraw`, { method: "POST" })
        : action === "delete" ? await send(adminAction(row, ""), { method: "DELETE" })
        : action === "complete" ? await send(adminAction(row, "complete"), { method: "POST", headers: json, body: JSON.stringify({ confirmed: ticked[row.id] ?? [] }) })
        : await send(adminAction(row, "decision"), { method: "POST", headers: json, body: JSON.stringify({ action, expectedStatus: row.status, reason: action === "reject" ? reason.trim() : undefined }) })
      if (response.status === 409 || response.status === 404) {
        const [now] = await Promise.all([readNow(row), server.refresh()])
        setConflict({ row, now })
      } else if (!response.ok) {
        const refused = response.status === 401 ? "Your sign-in has ended. Sign in again, then repeat the change. Nothing was saved."
          : response.status === 403 ? "You can no longer make this change. Nothing was saved. Ask your partner administrator if you need access."
          : "The change could not be saved. Check the request and try again."
        const message = (await response.json().catch(() => null))?.message || refused
        // A refusal can mean that access is gone. Read the list again: when that is refused too, the page is replaced at once.
        if (response.status === 401 || response.status === 403) await server.refresh()
        setNotice({ message, error: true })
      } else {
        setTicked(all => Object.fromEntries(Object.entries(all).filter(([id]) => id !== row.id)))
        await server.refresh()
        setNotice({ message: action === "approve" ? "Request approved." : action === "complete" ? "Request marked as completed." : dialogs[action].done })
        window.dispatchEvent(new Event("requests-changed"))
      }
    } catch {
      setNotice({ message: "The change could not be confirmed. Reload the list before you try again.", error: true })
    } finally {
      setDialog(open => open?.row.id === row.id ? null : open)
      setBusy(list => list.filter(id => id !== row.id))
    }
  }
  const ask = (row: ChangeRequest, decision: Decision, close?: () => void) => { close?.(); setReason(""); setDialog({ row, decision }) }

  // The row offers the next step only. The drawer offers all of them.
  const subject = rowSubjects(rows, row => `${subjectOf(row)}, ${kinds[row.kind].label}`)
  function buttons(row: ChangeRequest, close?: () => void, position?: number) {
    if (busy.includes(row.id)) return <span role="status">Saving request...</span>
    if (!admin) return row.status === "pending" && mine(row) ? <Button size="sm" variant="outline" aria-label={`Withdraw... ${subject(row, position)}`} onClick={() => ask(row, "withdraw", close)}>Withdraw...</Button> : null
    return <>
      {(row.status === "pending" || (close && row.status === "approved")) &&
        <Button size="sm" variant="outline" aria-label={`Reject... ${subject(row, position)}`} onClick={() => ask(row, "reject", close)}>Reject...</Button>}
      {/* The drawer warns that the author lost the right, so approval happens only there. */}
      {!close && row.status === "pending" && row.authorCanRequest === false && <span className={styles.muted}>Open to review</span>}
      {row.status === "pending" && (close || row.authorCanRequest !== false) && <Button size="sm" variant={close ? "default" : "outline"} aria-label={`Approve ${subject(row, position)}`} onClick={() => { close?.(); void run(row, "approve") }}>Approve</Button>}
      {close && row.status === "approved" && <Button size="sm" disabled={!allChecked(row, ticked[row.id])}
        onClick={() => { close(); void run(row, "complete") }}>Mark completed</Button>}
    </>
  }

  function details(row: ChangeRequest) {
    const guide = manualGuide(audience, row, guides)
    const impact = impactOf(audience, row)
    const ticks = ticked[row.id] ?? []
    const checklist = admin && row.status === "approved"
    return <>
      <div><span>Change</span><span className={`${styles.task} ${styles.value}`}>{guide?.missing ? kinds[row.kind].label : kinds[row.kind].task(row)}</span></div>
      {impact && <ImpactPreview key={`${row.customerId}:${row.id}:${row.updatedAt}`} row={row} impact={impact} send={send} />}
      {(!guide || guide.missing) && <>
        <Fact label={row.kind === "create_user" || row.kind === "create_shared_mailbox" ? "New address" : "Address"} value={row.subjectAddress} copy={row.subjectAddress} />
        <Fact label="Name" value={row.subjectName} copy={row.subjectName ?? undefined} />
        <Fact label={row.kind === "create_distribution_group" ? "New group address" : row.kind.includes("group") ? "Group address" : "Shared mailbox"} value={row.containerAddress} copy={row.containerAddress ?? undefined} />
        <Fact label="Group name" value={row.containerName} copy={row.containerName ?? undefined} />
        <Fact label="License" value={row.productTitle} copy={row.productTitle ?? undefined} />
      </>}
      <Fact label="Note" value={row.note} />
      <Fact label="Customer" value={admin && row.customerName} />
      <Fact label="Status" value={wording[row.status]} />
      {guide && (guide.missing
        ? <div role="alert">Request details are missing. Check with the customer before making any change.</div>
        : <Instructions key={row.id + row.status} guide={guide} />)}
      {admin && row.status === "pending" && row.authorCanRequest === false &&
        <div role="alert">The author can no longer request changes. Confirm this request with the customer before approving it.</div>}
      <Fact label="Requested by" value={creatorOf(row)} />
      <Fact label="Requested" value={formatDateTime(row.createdAt)} />
      <Fact label={admin ? "Decided by" : "Decided"} value={row.decidedAt && (admin ? [row.decidedByName || "Not recorded", formatDateTime(row.decidedAt)].join(" · ") : formatDateTime(row.decidedAt))} />
      <Fact label={row.status === "rejected" ? "Reason" : "Decision note"} value={row.reason} />
      <Fact label={admin ? "Completed by" : "Completed"} value={row.completedAt && (admin ? [row.completedByName || "Not recorded", formatDateTime(row.completedAt)].join(" · ") : formatDateTime(row.completedAt))} />
      {admin && row.confirmed.length > 0 && <div><fieldset className={styles.checklist}><legend>Confirmed by staff</legend>
        {row.checklist.filter(item => row.confirmed.includes(item.code)).map(item => <span key={item.code}>{item.label}</span>)}</fieldset></div>}
      {!admin && <Fact label="Next step" value={nextSteps[row.status]} />}
      {checklist && <div><fieldset className={styles.checklist}>
        <legend>Check every item, then mark the request completed</legend>
        {row.checklist.map(item => <label key={item.code} className={styles.check}>
          <input type="checkbox" checked={ticks.includes(item.code)} disabled={busy.includes(row.id)}
            onChange={event => setTicked(all => ({ ...all, [row.id]: event.target.checked ? [...ticks, item.code] : ticks.filter(code => code !== item.code) }))} />
          <span>{item.label}</span></label>)}
        <span className="field-helper-text" role="status">{allChecked(row, ticks) ? "Every item is checked." : `${ticks.length} of ${row.checklist.length} checked. Mark completed needs all of them.`}</span>
      </fieldset></div>}
      {admin && ["pending", "rejected", "cancelled"].includes(row.status) &&
        <Button size="sm" variant="outline" className={styles.remove} disabled={busy.includes(row.id)} onClick={() => ask(row, "delete")}>Delete request...</Button>}
    </>
  }

  const columns: Column<ChangeRequest>[] = [
    { key: "request", label: "Request", width: 260, min: 170, max: 600, sortable: false as const, text: subjectOf },
    ...(admin && !customerId ? [{ key: "customer", label: "Customer", width: 150, min: 110, max: 420, sortable: false as const, text: (row: ChangeRequest) => row.customerName,
      cell: (row: ChangeRequest) => <Match text={row.customerName} query={view.search} /> }] : []),
    { key: "status", label: "Status", width: 170, min: 130, max: 320, sortable: false as const, text: row => wording[row.status],
      cell: row => <Badge variant="outline" className={tone(row.status)}>{wording[row.status]}</Badge> },
    { key: "kind", label: "Type", width: 200, min: 140, max: 420, sortable: false as const, text: row => kinds[row.kind].label },
    { key: "creator", label: "Requested by", width: 160, min: 110, max: 420, sortable: false as const, text: creatorOf },
    { key: "created", label: "Requested", width: 140, min: 110, max: 300, sortable: false as const, text: row => formatDateTime(row.createdAt) },
    { key: "actions", label: "Actions", width: 180, min: 130, max: 420, sortable: false as const,
      text: row => row.status === "pending" ? admin ? row.authorCanRequest === false ? "Open to review" : "Approve or reject" : mine(row) ? "Withdraw" : "" : row.status === "approved" && admin ? "Open to complete" : "",
      cell: (row, position) => {
        const content = buttons(row, undefined, position)
        return content ? <div className={styles.actions}>{content}</div> : row.status === "approved" && admin ? <span className={styles.muted}>Open to complete</span> : "—"
      } },
  ]
  const kept = ["request", ...(admin && !customerId ? ["customer"] : []), "status", "actions", "kind", admin ? "created" : "creator"]
  const stats = !filtered && server.counts && admin

  return <div ref={surface} className={`portal-page-stack license-console-page ${styles.page}`}>
    <header className="autopilot-page-header">
      <div>
        <h1 ref={anchor} tabIndex={-1} className="page-heading">Change requests</h1>
        {stats && <div className="autopilot-stats" aria-live="polite">
          <span><b>{counts.pending}</b> waiting for approval</span><span><b>{counts.approved}</b> approved, to do</span></div>}
      </div>
      {canCreate && <Button onClick={() => setCreating(true)}><ClipboardList size={16} aria-hidden="true" /> New request</Button>}
    </header>
    <p className="license-console-operational-note">{admin
      ? "STYRIMP only records requests. A partner administrator makes each change in Microsoft 365 by hand and then marks it completed."
      : "Your partner makes each change by hand after approval. Nothing changes in Microsoft 365 before that."}</p>
    {notice && <div role={notice.error ? "alert" : "status"} className={notice.error ? "notice-banner notice-banner-error" : "notice-banner notice-banner-success"}>{notice.message}</div>}
    {conflictText && <div role="alert" className="notice-banner notice-banner-error">{conflictText}</div>}
    {server.failure && !server.counts
      ? <div className="notice-banner notice-banner-error orders-retry" role="alert"><span>{server.message || "Change requests could not be loaded."}</span>
        <Button variant="outline" onClick={() => retry()}>Try again</Button></div>
      : <InventoryTable selectable={false} noun="change requests" label="Change requests" storageKey={`styrimp:inventory:change-requests${admin ? "-admin" : ""}:${userId}`}
        server={server} total={server.counts ? counts[view.status as keyof typeof counts] ?? counts.all : undefined}
        rows={rows} columns={columns} defaults={{ keys: kept, widths: {}, height: 56 }}
        search={view.search} onSearch={search => show({ search: search.slice(0, 256) })} placeholder={admin ? "Customer, address or name" : "Address, name or license"}
        category={{ label: "Request status", options: tabs, counts, value: view.status, initial: "all", change: status => show({ status }) }}
        filters={[{ label: "Request type", value: view.kind, change: kind => show({ kind }), options: { "": "All request types", ...kindFilter } }]}
        clear={() => show({ status: "all", search: "", kind: "" })}
        empty={<div className="empty-panel" role="status">{!counts.all && !filtered
          ? admin ? "No change requests yet. Requests from customers will appear here."
            : canCreate ? "No change requests yet. Choose New request to ask your partner for a change." : "No change requests yet."
          : "No requests match. Try another status or clear the filters."}</div>}
        identity={row => ({ icon: <ClipboardList size={20} aria-hidden="true" />, secondary: aboutOf(row) })}
        details={row => details(row)} detailBusy={busy.length > 0} actions={buttons} />}
    {dialog && <RequestDialog title={dialogs[dialog.decision].title} submit={dialogs[dialog.decision].title}
      onClose={() => setDialog(null)} onSubmit={() => void run(dialog.row, dialog.decision)} busy={busy.includes(dialog.row.id)}
      disabled={dialog.decision === "reject" && (!reason.trim() || !!textProblem(reason))} destructive={dialog.decision !== "withdraw"}>
      <p>{admin && <>{dialog.row.customerName} · </>}<strong>{subjectOf(dialog.row)}</strong> · {kinds[dialog.row.kind].label}</p>
      {dialog.decision === "reject"
        ? <label><span className="field-label">Reason for rejection</span>
          {dialog.row.status === "approved" && <span className="field-helper-text">This request was approved. Rejecting it tells the customer why it cannot be done.</span>}
          <textarea className="ui-textarea" value={reason} onChange={event => setReason(event.target.value)} required maxLength={500} autoFocus />
          {textProblem(reason) && <span className="field-error-text" role="alert">{textProblem(reason)}</span>}
          <span className="field-helper-text">Visible to the customer. Up to 500 characters.</span></label>
        : dialog.decision === "delete" ? <p>This permanently removes the request. The audit record remains.</p>
          : <p>Withdraw this request? Its history stays visible.</p>}
    </RequestDialog>}
    {creating && customerId && <NewChangeRequest customerId={customerId} send={send} onClose={() => setCreating(false)} onRefused={() => void server.refresh()}
      onSent={status => { setCreating(false); setNotice({ message: sentMessage(status) }); void server.refresh() }} />}
  </div>
}
