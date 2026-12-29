"use client"

import { useCallback, useEffect, useRef, useState, type FormEvent } from "react"
import { Copy, Plus } from "lucide-react"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { formatDate, formatDateTime, parseDate, viennaTime } from "@/lib/datetime"
import { customerName } from "@/lib/webhooks"
import styles from "./Notifications.module.css"

const base = "/api/v1/admin/webhooks"
const areas = ["Requests", "Licenses", "Azure", "Devices", "Customers"]
type Receiver = {
  id: string; name: string; host: string; customerId: string | null; areas: string[]; enabled: boolean
  updatedAt: string; expiresAt: string | null; failingSince: string | null; lastDelivery: string | null
}
type List = { receivers: Receiver[]; customers: { id: string; name: string; tenantId: string }[]; jobsEnabled: boolean }
type Delivery = {
  id: string; type: string; createdAt: string; attempts: number; lastError: string | null
  deliveredAt: string | null; failedAt: string | null; nextAttemptAt: string | null
}
const example: Receiver = {
  id: "demo", name: "Service desk", host: "desk.example.test", customerId: "demo",
  updatedAt: "2026-12-20T08:54:00Z", areas: ["requests", "devices"], enabled: true, expiresAt: null, failingSince: null, lastDelivery: "2026-12-20T08:54:00Z",
}
const time = (date: string) => formatDateTime(date) + " Vienna"

/** The server refused the change, so nothing was saved. Any other failure leaves the result open. */
class Refused extends Error {}

async function request(path = "", body?: object) {
  const response = await fetch(base + path, { cache: "no-store", ...(body && {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body),
  }) })
  if (response.status >= 500) throw new Error("No clear answer.")
  const data = await response.json()
  if (!response.ok) throw new Refused(data.message || "Reload the page and check the receiver settings.")
  return data
}

export default function Webhooks({ preview, jobsEnabled }: { preview: boolean; jobsEnabled: boolean }) {
  const [list, setList] = useState<List | null>(preview ? {
    jobsEnabled, customers: [{ id: "demo", name: "Example Services", tenantId: "demo" }],
    receivers: [example, { ...example, id: "second", name: "Inventory", customerId: null, failingSince: example.lastDelivery }],
  } : null)
  const [editing, setEditing] = useState<Receiver | "new" | null>(null)
  const [secret, setSecret] = useState<{ id: string; secret: string; updatedAt: string } | null>(null)
  const [history, setHistory] = useState<{ id: string; rows: Delivery[] | null } | null>(null)
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 60000)
    return () => clearInterval(timer)
  }, [])
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState("")
  const [error, setError] = useState("")
  const reads = useRef(0)
  const openHistory = useRef<string | null>(null)
  const shownSecret = useRef<string | null>(null)
  const heading = useRef<HTMLHeadingElement>(null)

  /** Reads the list and the open history together. Only the newest read may change the page. */
  const refresh = useCallback(async () => {
    const read = ++reads.current
    const id = openHistory.current
    const [data, rows] = await Promise.all([request(), id ? request("/" + id + "/deliveries").catch(() => null) : null])
    if (read !== reads.current) return
    setList(data)
    if (id && id === openHistory.current) setHistory({ id, rows })
    if (shownSecret.current && !(data as List).receivers.some(h => h.id === shownSecret.current)) {
      shownSecret.current = null
      setSecret(null)
      setError("This receiver was deleted. Its signing secret no longer works.")
    }
  }, [])
  const showHistory = (id: string | null) => {
    openHistory.current = id
    if (!id) setHistory(null)
  }

  useEffect(() => {
    if (preview) return
    refresh().catch(() => setError("Could not load webhooks. Reload the page to try again."))
    // A receiver can turn off or start failing while the page is open.
    const timer = setInterval(() => { if (!document.hidden) refresh().catch(() => {}) }, 60000)
    return () => clearInterval(timer)
  }, [preview, refresh])

  // The form and the secret appear above the list, away from the button that opened them.
  const opened = secret?.secret ?? (editing === "new" ? "new" : editing?.id)
  useEffect(() => {
    if (!opened) return
    heading.current?.focus()
    return () => document.getElementById("webhooks")?.focus()
  }, [opened])

  async function run(id: string, operation: string, body: object = {}) {
    if (operation === "delete" && !confirm("Delete this receiver and its delivery history?")) return
    if (operation === "rotate" && !confirm("Replace the signing secret now? The old secret will stop working.")) return
    setNotice("")
    setError("")
    if (preview) { setNotice("Changes and deliveries are disabled in this preview."); return }
    setBusy(true)
    try {
      if (operation === "deliveries") {
        showHistory(history?.id === id ? null : id)
        await refresh()
        return
      }
      const result = await request(id ? "/" + id + "/" + operation : "", body)
      setEditing(null)
      if (operation === "delete" && openHistory.current === id) showHistory(null)
      if (result.secret) { shownSecret.current = result.id; setSecret(result) }
      if (result.error) setError(result.error)
      else setNotice(operation === "test" ? "The receiver accepted the test." : operation === "delete" ? "Receiver deleted." : "Receiver saved.")
      await refresh().catch(() => setError("The list could not be refreshed. Reload the page to see the current state."))
    } catch (e) {
      if (e instanceof Refused) { setError(e.message); return }
      if (operation === "deliveries") { setError("Could not load the deliveries. Try again."); return }
      // The change may be saved. Close the form so that it is not sent a second time.
      setEditing(null)
      const advice = !id ? "STYRIMP did not confirm the new receiver. If it is in the list, rotate its secret to get a valid one. Otherwise add it again."
        : operation === "rotate" ? "STYRIMP did not confirm the new secret. Rotate it again to get a valid one."
        : operation === "test" ? "STYRIMP did not get a result for the test. Check the receiver, then send it again."
        : "STYRIMP did not confirm the change. Check the list before you try again."
      setError(advice)
      // An old list would hide a saved change, so nothing can be added or changed until it is read again.
      setList(null)
      await refresh().catch(() => { setError(advice + " The list could not be loaded. Reload the page first.") })
    } finally { setBusy(false) }
  }

  async function copy(value: string) {
    try {
      await navigator.clipboard.writeText(value)
      setNotice("Signing secret copied.")
    } catch { setError("Select and copy the signing secret above.") }
  }

  function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const form = new FormData(event.currentTarget)
    const expiry = String(form.get("expiry")).trim()
    const date = parseDate(expiry)
    if (expiry && !date) { setError("Enter a valid expiry date as DD.MM.YYYY."); return }
    const selected = form.getAll("area")
    if (!selected.length) { setError("Select at least one area."); return }
    const current = editing === "new" ? null : editing
    void run(current?.id ?? "", "update", {
      name: form.get("name"), address: form.get("address") || null, customerId: form.get("customer") === "all" ? null : form.get("customer"),
      areas: selected, updatedAt: current?.updatedAt,
      expiresAt: expiry === formatDate(current?.expiresAt, "") ? current?.expiresAt ?? null : date ? viennaTime(date) : null,
      enabled: current?.enabled ?? false,
    })
  }

  const current = editing === "new" ? null : editing
  const receiver = secret && list?.receivers.find(h => h.id === secret.id)
  // The read before the new secret still shows the older version.
  const replaced = !!secret && !!receiver && Date.parse(receiver.updatedAt) > Date.parse(secret.updatedAt)
  const locked = busy || !!editing || !!secret
  return <section className={styles.panel} aria-labelledby="webhooks">
    <div className={styles.row}>
      <h2 id="webhooks" tabIndex={-1}>Webhooks</h2>
      <Button variant="outline" disabled={!list || locked} onClick={() => { setEditing("new"); setNotice(""); setError("") }}>
        <Plus size={16} aria-hidden />Add receiver
      </Button>
    </div>
    <p>Send signed events to another system. New receivers start turned off.</p>
    {list && !list.jobsEnabled && <p role="status">Background jobs are off. No events will be sent until jobs are running. You can still send a test.</p>}
    {editing && <form className={styles.stack} onSubmit={save} aria-labelledby="webhook-form">
      <h3 id="webhook-form" ref={heading} tabIndex={-1}>{current ? "Edit " + current.name : "Add receiver"}</h3>
      <div className={styles.columns}>
        <label>Name<Input name="name" required maxLength={100} defaultValue={current?.name} /></label>
        <label>{current ? "New HTTPS address (leave blank to keep " + current.host + ")" : "HTTPS address"}
          <Input name="address" type="url" required={!current} autoComplete="off" maxLength={2048} /></label>
        <label>Scope<select className="ui-input" name="customer" required defaultValue={current ? current.customerId ?? "all" : ""}>
          <option value="" disabled>Choose the scope</option>
          <option value="all">All customers</option>
          {list?.customers.map(c => <option key={c.id} value={c.id}>{customerName(list.customers, c.id)}</option>)}
        </select></label>
        <label>Expires at midnight in Vienna (optional)<Input name="expiry" placeholder="DD.MM.YYYY" defaultValue={formatDate(current?.expiresAt, "")} /></label>
      </div>
      <fieldset className={styles.brand}><legend>Areas</legend><div className={styles.actions}>
        {areas.map(area => <label key={area} className={styles.toggle}><input type="checkbox" name="area" value={area.toLowerCase()}
          defaultChecked={current?.areas.includes(area.toLowerCase())} />{area}</label>)}
      </div></fieldset>
      {current && <p>Changing the address or customer, or removing an area, clears waiting deliveries.</p>}
      <div className={styles.actions}>
        <Button disabled={busy}>Save receiver</Button>
        <Button type="button" disabled={busy} variant="ghost" onClick={() => { setEditing(null); setError("") }}>Cancel</Button>
      </div>
    </form>}
    {secret && <div className={styles.stack}>
      <h3 ref={heading} tabIndex={-1}>Signing secret</h3>
      <p>Save this signing secret now. You can only see it once.</p>
      {replaced && <p role="alert">Someone changed this receiver after the secret was created. If the secret does not work, rotate it again.</p>}
      <p><code>{secret.secret}</code></p>
      <div className={styles.actions}>
        <Button variant="outline" onClick={() => void copy(secret.secret)}>
          <Copy size={16} aria-hidden />Copy</Button>
        <Button disabled={busy} onClick={() => void run(secret.id, "test")}>Send test</Button>
        <Button variant="ghost" disabled={busy} onClick={() => { shownSecret.current = null; setSecret(null) }}>Done</Button>
      </div>
    </div>}
    {notice && <p role="status">{notice}</p>}
    {error && <p role="alert" className="notice-banner notice-banner-error">{error}</p>}
    {!list && !error && <p>Loading receivers…</p>}
    {list?.receivers.length === 0 && !editing && <p>No receivers yet.</p>}
    {list?.receivers.map(h => {
      const expired = h.expiresAt && Date.parse(h.expiresAt) <= now
      const state = expired ? "Expired" : !h.enabled ? "Off" : h.failingSince ? "Failing" : "On"
      return <article className={styles.receiver} key={h.id}>
        <div className={styles.row}>
          <p><strong>{h.name}</strong> · {h.host}</p>
          <p><Badge variant={state === "On" ? "success" : state === "Failing" ? "destructive" : "neutral"}>{state}</Badge>
            {state === "Failing" && h.failingSince && " since " + time(h.failingSince)}</p>
        </div>
        <p>{h.customerId ? customerName(list.customers, h.customerId) : "All customers"} · {areas.filter(a => h.areas.includes(a.toLowerCase())).join(", ")}</p>
        <p>Last delivery · {h.lastDelivery ? time(h.lastDelivery) : "None yet"}{h.expiresAt && " · Expires " + time(h.expiresAt)}</p>
        <div className={styles.actions}>
          <Button variant="outline" aria-label={(h.enabled ? "Turn off " : "Turn on ") + h.name} disabled={locked || (!!expired && !h.enabled)} onClick={() => void run(h.id, "update", {
            name: h.name, areas: h.areas, updatedAt: h.updatedAt, customerId: h.customerId, enabled: !h.enabled, expiresAt: h.expiresAt,
          })}>{h.enabled ? "Turn off" : "Turn on"}</Button>
          <Button variant="ghost" aria-label={"Edit " + h.name} disabled={locked} onClick={() => { setEditing(h); setError(""); setNotice("") }}>Edit</Button>
          <Button variant="ghost" aria-label={"Rotate secret of " + h.name} disabled={locked} onClick={() => void run(h.id, "rotate", { updatedAt: h.updatedAt })}>Rotate secret</Button>
          <Button variant="ghost" aria-label={"Send test to " + h.name} disabled={locked || !!expired} onClick={() => void run(h.id, "test")}>Send test</Button>
          <Button variant="ghost" aria-label={(history?.id === h.id ? "Hide deliveries of " : "Deliveries of ") + h.name}
            aria-expanded={history?.id === h.id} aria-controls={"deliveries-" + h.id} disabled={locked} onClick={() => void run(h.id, "deliveries")}>{history?.id === h.id ? "Hide deliveries" : "Deliveries"}</Button>
          <Button variant="ghost" aria-label={"Delete " + h.name} disabled={locked} onClick={() => void run(h.id, "delete", { updatedAt: h.updatedAt })}>Delete</Button>
        </div>
        <div id={"deliveries-" + h.id} className={styles.panelList}>{history?.id === h.id && (!history.rows ? <p role="status">Could not load the deliveries. STYRIMP tries again every minute.</p> : history.rows.length ? history.rows.map(d => <div key={d.id}>
          <p>{d.type} · {time(d.createdAt)} · Attempts {d.attempts}</p>
          <p>{d.deliveredAt ? "Delivered " + time(d.deliveredAt) : d.nextAttemptAt ? "Next attempt " + time(d.nextAttemptAt) : "Failed"} {d.lastError}</p>
        </div>) : <p>No deliveries yet.</p>)}</div>
      </article>
    })}
  </section>
}
