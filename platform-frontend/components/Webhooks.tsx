"use client"

import { useEffect, useState, type FormEvent } from "react"
import { Copy, Plus } from "lucide-react"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { formatDate, formatDateTime, parseDate, viennaTime } from "@/lib/datetime"
import styles from "./Notifications.module.css"

const base = "/api/v1/admin/webhooks"
const areas = ["Requests", "Licenses", "Azure", "Devices", "Customers"]
type Receiver = {
  id: string; name: string; host: string; customerId: string | null; areas: string[]; enabled: boolean
  updatedAt: string; expiresAt: string | null; failingSince: string | null; lastDelivery: string | null
}
type List = { receivers: Receiver[]; customers: { id: string; name: string }[]; jobsEnabled: boolean }
type Delivery = {
  id: string; type: string; createdAt: string; attempts: number; lastError: string | null
  deliveredAt: string | null; failedAt: string | null; nextAttemptAt: string | null
}
const example: Receiver = {
  id: "demo", name: "Service desk", host: "desk.example.test", customerId: "demo",
  updatedAt: "2026-12-20T08:54:00Z", areas: ["requests", "devices"], enabled: true, expiresAt: null, failingSince: null, lastDelivery: "2026-12-20T08:54:00Z",
}
const time = (date: string) => formatDateTime(date) + " Vienna"

async function request(path = "", body?: object) {
  const response = await fetch(base + path, { cache: "no-store", ...(body && {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body),
  }) })
  const data = await response.json()
  if (!response.ok) throw new Error(data.message || "Reload the page and check the receiver settings.")
  return data
}

export default function Webhooks({ preview, jobsEnabled }: { preview: boolean; jobsEnabled: boolean }) {
  const [list, setList] = useState<List | null>(preview ? {
    jobsEnabled, customers: [{ id: "demo", name: "Example Services" }],
    receivers: [example, { ...example, id: "second", name: "Inventory", customerId: null, failingSince: example.lastDelivery }],
  } : null)
  const [editing, setEditing] = useState<Receiver | "new" | null>(null)
  const [secret, setSecret] = useState<{ id: string; secret: string } | null>(null)
  const [history, setHistory] = useState<{ id: string; rows: Delivery[] } | null>(null)
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 60000)
    return () => clearInterval(timer)
  }, [])
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState("")
  const [error, setError] = useState("")
  useEffect(() => {
    if (preview) return
    let active = true
    request().then(data => { if (active) setList(data) }).catch(() => {
      if (active) setError("Could not load webhooks. Reload the page to try again.")
    })
    // A receiver can turn off or start failing while the page is open.
    const timer = setInterval(() => {
      if (!document.hidden) request().then(data => { if (active) setList(data) }).catch(() => {})
    }, 60000)
    return () => { active = false; clearInterval(timer) }
  }, [preview])

  async function run(id: string, operation: string, body: object = {}) {
    if (operation === "delete" && !confirm("Delete this receiver and its delivery history?")) return
    if (operation === "rotate" && !confirm("Replace the signing secret now? The old secret will stop working.")) return
    setBusy(true)
    setNotice("")
    setError("")
    try {
      if (preview) { setNotice("Changes and deliveries are disabled in this preview."); return }
      const path = id ? "/" + id + "/" + operation : ""
      if (operation === "deliveries") {
        setHistory(history?.id === id ? null : { id, rows: await request(path) })
        return
      }
      const result = await request(path, body)
      setEditing(null)
      setHistory(null)
      if (result.secret) {
        setSecret(result)
        document.getElementById("webhooks")?.scrollIntoView()
      }
      if (result.error) setError(result.error)
      else setNotice(operation === "test" ? "The receiver accepted the test." : operation === "delete" ? "Receiver deleted." : "Receiver saved.")
      setList(await request())
    } catch (e) {
      setError(e instanceof Error && e.name === "Error" ? e.message : "Could not confirm the change. Reload the page before trying again.")
    } finally { setBusy(false) }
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
      name: form.get("name"), address: form.get("address") || null, customerId: form.get("customer") || null,
      areas: selected, updatedAt: current?.updatedAt,
      expiresAt: expiry === formatDate(current?.expiresAt, "") ? current?.expiresAt ?? null : date ? viennaTime(date) : null,
      enabled: current?.enabled ?? false,
    })
  }

  const current = editing === "new" ? null : editing
  const locked = busy || !!editing || !!secret
  return <section className={styles.panel} aria-labelledby="webhooks">
    <div className={styles.row}>
      <h2 id="webhooks">Webhooks</h2>
      <Button variant="outline" disabled={!list || locked} onClick={() => { setEditing("new"); setNotice(""); setError("") }}>
        <Plus size={16} aria-hidden />Add receiver
      </Button>
    </div>
    <p>Send signed events to another system. New receivers start turned off.</p>
    {list && !list.jobsEnabled && <p role="status">Background jobs are off. No events will be sent until jobs are running. You can still send a test.</p>}
    {editing && <form className={styles.stack} onSubmit={save}>
      <div className={styles.columns}>
        <label>Name<Input name="name" required maxLength={100} defaultValue={current?.name} /></label>
        <label>{current ? "New HTTPS address (leave blank to keep " + current.host + ")" : "HTTPS address"}
          <Input name="address" type="url" required={!current} autoComplete="off" maxLength={2048} /></label>
        <label>Scope<select className="ui-input" name="customer" defaultValue={current?.customerId ?? ""}>
          <option value="">All customers</option>
          {list?.customers.map(c => <option key={c.id} value={c.id}>{c.name}</option>)}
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
      <p>Save this signing secret now. You can only see it once.</p>
      <p><code>{secret.secret}</code></p>
      <div className={styles.actions}>
        <Button variant="outline" onClick={() => navigator.clipboard.writeText(secret.secret)
          .then(() => setNotice("Signing secret copied.")).catch(() => setError("Select and copy the signing secret above."))}>
          <Copy size={16} aria-hidden />Copy</Button>
        <Button disabled={busy} onClick={() => void run(secret.id, "test")}>Send test</Button>
        <Button variant="ghost" disabled={busy} onClick={() => setSecret(null)}>Done</Button>
      </div>
    </div>}
    {notice && <p role="status">{notice}</p>}
    {error && <p role="alert" className="notice-banner notice-banner-error">{error}</p>}
    {!list && !error && <p>Loading receivers…</p>}
    {list?.receivers.length === 0 && !editing && <p>No receivers yet.</p>}
    {list?.receivers.map(h => {
      const expired = h.expiresAt && Date.parse(h.expiresAt) <= now
      const state = expired ? "Expired" : !h.enabled ? "Off" : h.failingSince ? "Failing" : "On"
      return <article className={styles.panel} key={h.id}>
        <div className={styles.row}>
          <p><strong>{h.name}</strong> · {h.host}</p>
          <p><Badge variant={state === "On" ? "success" : state === "Failing" ? "destructive" : "neutral"}>{state}</Badge>
            {state === "Failing" && h.failingSince && " since " + time(h.failingSince)}</p>
        </div>
        <p>{h.customerId ? list.customers.find(c => c.id === h.customerId)?.name ?? "Unknown customer" : "All customers"} · {areas.filter(a => h.areas.includes(a.toLowerCase())).join(", ")}</p>
        <p>Last delivery · {h.lastDelivery ? time(h.lastDelivery) : "None yet"}{h.expiresAt && " · Expires " + time(h.expiresAt)}</p>
        <div className={styles.actions}>
          <Button variant="outline" disabled={locked || (!!expired && !h.enabled)} onClick={() => void run(h.id, "update", {
            name: h.name, areas: h.areas, updatedAt: h.updatedAt, customerId: h.customerId, enabled: !h.enabled, expiresAt: h.expiresAt,
          })}>{h.enabled ? "Turn off" : "Turn on"}</Button>
          <Button variant="ghost" disabled={locked} onClick={() => { setEditing(h); setError(""); setNotice(""); document.getElementById("webhooks")?.scrollIntoView() }}>Edit</Button>
          <Button variant="ghost" disabled={locked} onClick={() => void run(h.id, "rotate")}>Rotate secret</Button>
          <Button variant="ghost" disabled={locked || !!expired} onClick={() => void run(h.id, "test")}>Send test</Button>
          <Button variant="ghost" disabled={locked} onClick={() => void run(h.id, "deliveries")}>{history?.id === h.id ? "Hide deliveries" : "Deliveries"}</Button>
          <Button variant="ghost" disabled={locked} onClick={() => void run(h.id, "delete")}>Delete</Button>
        </div>
        {history?.id === h.id && (history.rows.length ? history.rows.map(d => <div key={d.id}>
          <p>{d.type} · {time(d.createdAt)} · Attempts {d.attempts}</p>
          <p>{d.deliveredAt ? "Delivered " + time(d.deliveredAt) : d.nextAttemptAt ? "Next attempt " + time(d.nextAttemptAt) : "Failed"} {d.lastError}</p>
        </div>) : <p>No deliveries yet.</p>)}
      </article>
    })}
  </section>
}
