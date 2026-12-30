"use client"

import { useState } from "react"
import { FileText } from "lucide-react"
import { InventoryTable, type Column } from "@/components/inventory/InventoryTable"
import { useServerPages, type ServerPage } from "@/components/inventory/useServerPages"
import { Button } from "@/components/ui/button"
import { OverlayGuard } from "@/components/ui/overlay-guard"
import { Textarea } from "@/components/ui/textarea"
import { useBusy } from "@/lib/busy"
import { buildLinks } from "@/lib/navigation"
import { date, month } from "@/lib/billing"
import { postQuotation, quotationAmount, quotationNotice, quotationPath, quotationState, quotationStates, type Quotation } from "@/lib/quotations"
import { BillingTabs } from "./AzureUsage"
import { EstimateDialog } from "./CreateEstimate"
import styles from "./Quotations.module.css"

type Props = {
  customerId: string; name: string; userId?: string; staff?: boolean; canAnswer?: boolean; preview?: Quotation[]
}
const cycle = (key: string) => key[0] + key.slice(1).toLowerCase()
const status = (q: Quotation) => quotationStates[q.status] + (q.convertedAt ? " · Requests created" : q.expired ? " · Expired" : "")
const totals = (q: Quotation) => q.totals.map(t => cycle(t.billingCycle) + " · " + quotationAmount(t.amount, q.currency))
const columns: Column<Quotation>[] = [
  { key: "label", label: "Quotation", text: q => q.label, width: 256, min: 180, max: 480, sortable: false },
  { key: "status", label: "Status", text: status, width: 160, min: 132, max: 280, sortable: false },
  { key: "until", label: "Valid until", text: q => date(q.validUntil), width: 140, min: 112, max: 200, sortable: false },
  { key: "total", label: "Totals excluding VAT", text: q => totals(q).join(", "),
    cell: q => totals(q).map(t => <div key={t}>{t}</div>), width: 240, min: 196, max: 380, sortable: false },
  { key: "sent", label: "Sent", text: q => q.sentAt && date(q.sentAt), width: 136, min: 112, max: 220, sortable: false },
  { key: "lines", label: "Products", text: q => String(q.items.length), width: 104, min: 84, max: 180, sortable: false },
  { key: "created", label: "Created", text: q => date(q.createdAt), width: 132, min: 110, max: 220, sortable: false },
]
const layout = { keys: ["label", "status", "until", "total", "sent"], widths: {}, height: 56 }
const actions = {
  send: "Send quotation", revise: "Revise quotation", withdraw: "Withdraw quotation", delete: "Delete version",
  convert: "Create requests", accept: "Accept quotation", decline: "Decline quotation",
}
type Action = keyof typeof actions
const feedback = {
  send: "Quotation sent to the portal.", revise: "New draft saved at current prices.", withdraw: "Quotation withdrawn.",
  delete: "Version deleted.", convert: "Local requests created. No order was placed.", accept: "Quotation accepted.", decline: "Quotation declined.",
}

export default function Quotations({ customerId, name, userId, staff = false, canAnswer, preview }: Props) {
  const [state, setState] = useState("all")
  const [requests, setRequests] = useState("")
  const [search, setSearch] = useState("")
  const [busy, setBusy] = useState(false)
  useBusy(busy)
  const [message, setMessage] = useState("")
  const [edit, setEdit] = useState<Quotation>()
  const [demo, setDemo] = useState(preview)
  const path = quotationPath(customerId, staff)
  const server = useServerPages<Quotation, ServerPage<Quotation>>(path, new URLSearchParams({ state, requests, search }).toString(),
    fetch, { enabled: !preview })
  const options = { all: "All", ...quotationStates }
  const categories = Object.fromEntries(Object.entries(options).filter(([key]) => staff || key !== "draft"))
  const matches = demo?.filter(q => (!requests || Boolean(q.convertedAt) === (requests === "created")) &&
    [q.label, ...q.items.map(l => l.name)].some(v => v.toLowerCase().includes(search.trim().toLowerCase())))
  const rows = matches?.filter(q => state === "all" || quotationState(q) === state) ?? server.page?.items ?? []
  const counts = Object.fromEntries(Object.keys(categories).map(key => [key,
    matches?.filter(q => key === "all" || quotationState(q) === key).length ?? server.page?.counts[key] ?? 0]))
  function clear() { setSearch(""); setState("all"); setRequests("") }
  async function change(q: Quotation, action: Action, note: string, close: () => void) {
    setBusy(true)
    setMessage("")
    try {
      if (demo) {
        const updated = { ...q }
        if (action === "accept" || action === "decline") {
          updated.status = action === "accept" ? "accepted" : "declined"
          updated.answerNote = note
        }
        if (action === "withdraw") updated.status = "withdrawn"
        if (action === "send") updated.status = "sent"
        if (action === "convert") updated.convertedAt = q.updatedAt
        if (action === "revise") {
          updated.status = "draft"
          updated.version++
          updated.label = q.label.split(" ")[0] + " v" + updated.version
          updated.id = updated.label
          setDemo([updated, ...demo])
        } else setDemo(demo.filter(d => d.id !== q.id || action !== "delete").map(d => d.id === q.id ? updated : d))
      } else {
        await postQuotation(path + "/" + q.id + "/" + action, { updatedAt: q.updatedAt, note, confirm: action === "delete" })
      }
      close()
      if (action === "revise") clear()
      setMessage(feedback[action])
      if (!demo) await server.refresh()
    } catch (error) {
      // The change may have been saved although the answer got lost. Show what is stored now.
      if (!demo) void server.refresh()
      throw error
    } finally { setBusy(false) }
  }
  return <section className="billing-page">
    <h1 className="page-heading">{staff ? "Billing" : "Quotations"}</h1>
    {staff && <><BillingTabs tab="quotations" /><h2>Quotations</h2></>}
    <p>{quotationNotice}</p>
    {message && <p role="status">{message}</p>}
    <InventoryTable noun="quotations" label="Quotations" selectable={false} storageKey={"quotations-" + (userId ?? "preview")}
      rows={rows} total={demo ? rows.length : server.page?.total} server={demo ? undefined : { ...server, nextCursor: server.page?.nextCursor ?? null }}
      columns={columns} defaults={layout} identity={q => ({ icon: <FileText size={20} />, copy: q.label,
        secondary: q.items[0].name + (q.items.length > 1 ? " +" + (q.items.length - 1) : "") })}
      category={{ label: "Quotation status", value: state, change: setState, initial: "all", options: categories, counts }}
      filters={[{ label: "Requests", value: requests, change: setRequests, options: { "": "All quotations", created: "Requests created", none: "No requests" } }]}
      search={search} onSearch={v => setSearch(v.slice(0, 100))} placeholder="Number or product" clear={clear}
      empty={<div className="empty-panel">{search || state !== "all" || requests ? "No quotations match these filters."
        : staff ? "No quotations yet. Open Licenses in Billing and create an estimate." : "Your partner has not sent any quotations yet."}</div>}
      retainDetail={!server.denied} detailBusy={busy} details={(row, close) => <Details key={row.id} initial={row} path={path} customerId={customerId} staff={staff} canAnswer={canAnswer}
        preview={Boolean(preview)} busy={busy} edit={q => { close(); setEdit(q) }} change={(q, action, note) => change(q, action, note, close)} />} />
    {edit && !server.denied && <EstimateDialog draft={edit} customer={{ id: customerId, name, effectiveCurrency: edit.currency }} preview={Boolean(preview)}
      close={() => setEdit(undefined)} saved={() => { setEdit(undefined); setMessage("Draft saved at current prices."); void server.refresh() }} />}
  </section>
}

function Details({ initial, customerId, staff, canAnswer, path, preview, busy, change, edit }: {
  initial: Quotation; customerId: string; staff: boolean; canAnswer?: boolean; path: string; preview: boolean; busy: boolean
  change: (q: Quotation, action: Action, note: string) => Promise<void>; edit: (q: Quotation) => void
}) {
  // Keep the revision the person opened, even if a background list refresh sees a later answer.
  const [q] = useState(initial)
  const [note, setNote] = useState(q.answerNote ?? "")
  const [confirm, setConfirm] = useState<Action>()
  const [error, setError] = useState("")
  const answer = !staff && canAnswer && !q.expired && !q.replaced && !q.convertedAt && ["sent", "accepted", "declined"].includes(q.status)
  function action(key: Action, primary = false) {
    return <Button disabled={busy} variant={key === "delete" && confirm ? "destructive" : primary ? "default" : "outline"}
      onClick={async () => {
        setError("")
        if (!confirm && ["delete", "convert", "withdraw", "send", "revise"].includes(key)) return setConfirm(key)
        try { await change(q, key, staff ? "" : note) }
        catch (e) { setError(e instanceof Error && !(e instanceof TypeError) ? e.message : "Close and reopen the quotation to check its status.") }
      }}>{confirm ? "Confirm " + actions[key].toLowerCase() : actions[key]}</Button>
  }
  return <section className={styles.detail}>
    {answer && <OverlayGuard busy={busy} dirty={note !== (q.answerNote ?? "")} />}
    <strong>{status(q)}</strong>
    <p>Valid until {date(q.validUntil)} · Price list {month(q.priceListMonth)}</p>
    <p>{quotationNotice}</p>
    {q.items.map(({ item, name, unitPrice, total, requestId }, index) => <section key={index}>
      <strong>{index + 1}. {name}</strong>
      <p>{item.productId}:{item.skuId} · {item.termDuration === "P1M" ? "1 month" : item.termDuration === "P1Y" ? "1 year" : "3 years"} · {item.billingPlan}</p>
      <p>{item.quantity} × {quotationAmount(unitPrice, q.currency)} = {quotationAmount(total, q.currency)}</p>
      {staff && requestId && <a className="summary-link" href={buildLinks({ variant: "admin", roles: [], customerId }).orders +
        "&requestId=" + encodeURIComponent(requestId)}>Open request for line {index + 1}</a>}
    </section>)}
    <section><strong>Totals excluding VAT</strong>{totals(q).map(t => <p key={t}>{t}</p>)}</section>
    <p>Created {date(q.createdAt)}{q.sentAt && " · Sent " + date(q.sentAt)}
      {q.answeredAt && " · Answered " + date(q.answeredAt)}{q.convertedAt && " · Requests created " + date(q.convertedAt)}</p>
    {q.note && <p>Note · {q.note}</p>}
    {q.answerNote && <p>Customer note · {q.answerNote}</p>}
    {q.replaced && <p>A newer version was sent.</p>}
    {q.expired && !q.convertedAt && <p>{staff ? "This version expired. Update a draft or create a new quotation." : "This version expired. Ask your partner for a new quotation."}</p>}
    {answer && <label>Note for your partner (optional)<Textarea disabled={busy} maxLength={500} rows={3} value={note} onChange={e => setNote(e.target.value)} /></label>}
    {confirm && <p role="status">{{
      delete: q.status === "draft" ? "Permanently delete this draft?" : "Permanently delete this version? It will also disappear from the customer portal.",
      convert: "Create one local license request per line? No order will be placed.",
      send: "Show this quotation in the customer portal and replace any sent version? No email will be sent.",
      withdraw: "Withdraw this quotation? The customer will no longer be able to answer.",
      revise: "Start a new draft at current prices? The previous version stays available until you send the draft.",
      accept: "", decline: "",
    }[confirm]}</p>}
    <div className={styles.actions}>
      {confirm ? <><Button disabled={busy} variant="ghost" onClick={() => { setConfirm(undefined); setError("") }}>Cancel</Button>{action(confirm, true)}</> : <>
        {staff && !q.convertedAt && <>
          {q.status === "draft" && <><Button variant="outline" onClick={() => edit(q)}>Edit draft</Button>{!q.expired && action("send", true)}</>}
          {q.status === "accepted" && !q.expired && action("convert", true)}
          {["sent", "declined", "withdrawn"].includes(q.status) && !q.replaced && action("revise")}
          {["sent", "accepted"].includes(q.status) && action("withdraw")}
          {action("delete")}
        </>}
        {answer && <>{q.status !== "accepted" && action("accept", true)}{q.status !== "declined" && action("decline")}</>}
        {preview ? <Button variant="outline" disabled>Download PDF</Button> :
          <a className="ui-button ui-button-outline" download href={path + "/" + q.id + "/pdf"}>Download PDF</a>}
      </>}
    </div>
    {error && <p role="alert">{error}</p>}
  </section>
}
