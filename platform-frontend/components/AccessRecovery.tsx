"use client"

import { useEffect, useRef, useState } from "react"
import { CircleAlert, CircleCheck, Copy } from "lucide-react"
import { CopyValue, Drawer } from "@/components/inventory/InventoryTable"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { concerns, recoveryActions, serviceTitle, roleTitle, statusTitle, type Recovery, type RecoveryCustomer } from "@/lib/access-recovery"
import { formatDateTime } from "@/lib/datetime"
import { buildLinks } from "@/lib/navigation"
import styles from "./AccessRecovery.module.css"

const endpoint = "/api/v1/admin/access-recovery"
const denied = "Only partner administrators can review access. Sign in with an administrator account."
const failed = "Could not load customer access. Check your connection and try again."
const stale = "Access changed during review. No pause was lifted. Check the current list again."
const writeFailed = "The change was saved, but the access record could not be written. Customers are still paused. Check disk space and permissions on the server."
const preserved = "Suspensions, revoked access and disabled sign-in stay in place."

function Difference({ entry }: { entry: string }) {
  const [tenant, ...parts] = entry.split(" ")
  const detail = parts.join(" ")
  const person = /^person (\S+) guest (.*)$/.exec(detail)
  const customer = /^customer (absent from record )?(\S+)$/.exec(detail)
  const field = (label: string, value: string) => <div><dt>{label}</dt><dd>{value}<CopyValue label={label} value={value} /></dd></div>
  return <dl className={styles.difference}>
    {field("Tenant ID", tenant)}
    {person ? <>{field("Person object ID", person[1])}{person[2] && field("Guest ID", person[2])}</>
      : customer ? <>{field("Customer ID", customer[2])}<div><dt>{customer[1] ? "Missing from" : "Conflict"}</dt><dd>{customer[1] ? "Access record" : "The customer ID and tenant ID do not belong together in the restored data."}</dd></div></>
      : <div><dt>Difference</dt><dd>{detail}</dd></div>}
  </dl>
}

function Evidence({ customer: c, unmatched }: { customer: RecoveryCustomer; unmatched: string[] }) {
  const [copy, setCopy] = useState("")
  return <section className={styles.evidence}>
    {unmatched.length > 0 && <aside className={styles.notice}><strong>Check these differences against your records</strong>
      {unmatched.map(entry => <Difference key={entry} entry={entry} />)}</aside>}
    <div><span>Tenant ID<small>{c.tenantId}</small></span><Button variant="ghost" aria-label="Copy tenant ID" onClick={async () => {
      try { await navigator.clipboard.writeText(c.tenantId); setCopy("Copied") } catch { setCopy("Select the tenant ID and copy it manually.") }
    }}><Copy size={16} /></Button></div>
    <small role="status">{copy}</small>
    <div>Customer status <strong>{statusTitle(c.status)}</strong></div>
    <div>Customer sign-in <strong>{c.portalSignInEnabled ? "On" : "Off"}</strong></div>
    <div>Allowed services <span>{c.allowedModules.map(serviceTitle).join(", ") || "None"}</span></div>
    <div>Turned off by customer <span>{c.disabledModules.map(serviceTitle).join(", ") || "None"}</span></div>
    {c.guests.length > 0 && <h3>Former guest accounts · No access ({c.guests.length})</h3>}
    {c.guests.map(g => <p key={g.id}>{g.displayName} {g.email}<small>Object {g.entraOid} · Home tenant {g.homeTenantId}</small>{g.suspendedAt && <strong>Suspended since {formatDateTime(g.suspendedAt)} (Vienna)</strong>}</p>)}
    <h3>People ({c.people.length})</h3>
    {c.people.map(p => <p key={p.id}>{p.displayName} {p.email}<small>Object {p.objectId} · Tenant {p.tenantId}</small>
      {p.status} · {roleTitle(p.role)}{p.mayRequestChanges && " · May request changes (removed when access opens)"}{!p.userId && " · No linked account"}
      {p.guestKey && <small>Earlier guest {p.guestKey} · Home tenant {p.guestHomeTenant} · No guest access</small>}</p>)}
  </section>
}

async function readReview(signal?: AbortSignal) {
  try {
    const response = await fetch(endpoint, { cache: "no-store", signal })
    return { current: response.ok ? await response.json() as Recovery : null, forbidden: response.status === 403 }
  } catch {
    return { current: null, forbidden: false }
  }
}

type Preview = { scene: string; data: Recovery }
type Action = "check" | "all" | RecoveryCustomer

export default function AccessRecovery({ preview }: { preview?: Preview }) {
  const [data, setData] = useState<Recovery | null>(preview?.data ?? null)
  const [message, setMessage] = useState(preview?.scene === "failed" ? failed : preview?.scene === "denied" ? denied : "")
  const [busy, setBusy] = useState(!preview || preview.scene === "loading")
  const [reviewed, setReviewed] = useState<string[]>([])
  const [selected, setSelected] = useState<RecoveryCustomer | null>(null)
  const [verified, setVerified] = useState(false)
  const [confirm, setConfirm] = useState<Action | null>(null)
  const [help, setHelp] = useState(false)
  const heading = useRef<HTMLHeadingElement>(null)
  const links = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview: !!preview })

  function load(signal?: AbortSignal, problem = "") {
    return readReview(signal).then(({ current, forbidden }) => {
      if (signal?.aborted) return
      setData(current)
      setMessage(forbidden ? denied : [problem, !current && failed].filter(Boolean).join(" "))
      setBusy(false)
    })
  }
  useEffect(() => {
    if (preview) return
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [preview])

  async function submit(action: Action) {
    if (!data || busy) return
    setBusy(true)
    setMessage("")
    setReviewed([])
    const fingerprints = action === "all" ? reviewed : action === "check" ? [] : [action.fingerprint]
    try {
      if (preview) {
        if (preview.scene === "changed") { setMessage(stale); return }
        const customers = data.state === "waiting" ? [] : data.customers.filter(c => !fingerprints.includes(c.fingerprint))
        setData({ ...data, customers, needsCheck: false, state: customers.length ? "held" : "none",
          recordApplied: action === "check" || data.recordApplied, since: null, reason: null })
        return
      }
      const path = action === "all" ? "open-all" : action === "check" ? "check" : "open/" + encodeURIComponent(action.tenantId)
      const response = await fetch(endpoint + "/" + path, { method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ revision: data.revision, fingerprints }) })
      if (response.status === 403) { setData(null); setMessage(denied); return }
      const result = await response.json()
      if (response.ok) setData(result)
      else await load(undefined, response.status === 409 ? result.message || stale : result.code === "ACCESS_WRITE_FAILED" ? writeFailed :
        "The change could not be confirmed. Check the current state before trying again.")
    } catch {
      await load(undefined, "The connection was interrupted. Check the current state before trying again.")
    } finally {
      setBusy(false)
      setConfirm(null)
      requestAnimationFrame(() => heading.current?.focus())
    }
  }

  const actions = data && recoveryActions(data, reviewed)
  const count = data?.customers.length ?? 0
  const waiting = data?.state === "waiting"
  const differences = (c: RecoveryCustomer) => data?.unmatched.filter(x => concerns(x, c)) ?? []
  const close = () => { setSelected(null); setVerified(false) }
  return <div className={styles.page}>
    <header>
      <a href={links.settings}>Settings</a> / <a href={links.customerSignIn}>Customer sign-in</a>
      <div className="portal-page-title"><h1 ref={heading} tabIndex={-1}>Access recovery</h1>
        <Button variant="outline" disabled={busy} onClick={() => {
          if (preview) { window.location.reload(); return }
          setBusy(true); setReviewed([]); void load()
        }}>Refresh list</Button>
      </div>
      {data?.reason} {data?.since && <>· Paused since {formatDateTime(data.since)} (Vienna time)</>}
    </header>
    {message && <p role="alert" className={styles.notice}>{message}</p>}
    {busy && !confirm && <p role="status">Loading customer access…</p>}
    {data && actions && !busy && ![failed, denied].includes(message) && (data.state === "none"
      ? <section className={styles.notice} role="status"><strong className={styles.ok}>No recovery pauses</strong><p>{preserved}</p></section>
      : <>
        <section className={styles.notice} role="status">
          <strong className={styles.warning}><CircleAlert size={18} /> {count ? `Customer access paused for ${count} of ${data.total} customers` : "Customer access is paused"}</strong>
          <p>{count ? "Sign-in, existing sessions and customer mail are paused for affected customers." : "New customers cannot sign in yet."} MSP staff can still sign in.</p>
        </section>
        <section className={styles.panel}>
          <div><h2>Access record</h2><span className={data.recordApplied && !data.needsCheck ? styles.ok : styles.warning}>
            {data.recordApplied && !data.needsCheck && <CircleCheck size={16} />}{waiting ? "Waiting to write" : data.needsCheck ? "Check required" : data.recordApplied ? "Applied" : "Missing or unusable"}</span></div>
          <div className={styles.record}><div><strong>{waiting ? "Customers are still paused" : data.needsCheck ? "Check the record before reviewing access" :
            !data.recordApplied ? "No access record applied" : data.unmatched.length ? `${data.unmatched.length} unmatched ${data.unmatched.length === 1 ? "entry" : "entries"}` : "No unmatched entries"}</strong>
            <small>{waiting ? "Check free space and write permissions on the server, then retry." : data.needsCheck ?
              "Apply any available restrictions and refresh the list. This does not lift a pause." :
              !data.recordApplied ? "Apply a trusted copy on the server with sudo ./access.sh use-record <file>, or check and lift each pause separately." :
              data.unmatched.length ? "Resolve the differences against your records. Lift each pause separately." :
              count ? "Review every customer before lifting all pauses." : "The record allows you to lift the general pause."}</small></div>
            <Button variant="ghost" onClick={() => setHelp(true)}>How to check</Button>
          </div>
          {data.unmatched.length > 0 && <details><summary>Entries to check</summary>{data.unmatched.map(x => <Difference key={x} entry={x} />)}</details>}
          {data.needsCheck && <div><Button onClick={() => setConfirm("check")}>{waiting ? "Retry write" : "Check record"}</Button></div>}
        </section>
        <section className={styles.panel}>
          <div><h2>Customers</h2></div>
          {!count && !data.needsCheck && (actions.openAll
            ? <div><p>There are no customers to review. The general pause still blocks first sign-in.</p>
              <Button onClick={() => setConfirm("all")}>Lift pause</Button></div>
            : <p>Add the customers in the console, suspend those who must stay out, then lift each pause separately.</p>)}
          {data.customers.map(c => <div key={c.id}>
            <div className={styles.name}><strong>{c.name}</strong><small>{differences(c).length ? "Unmatched entries" : c.status !== "active" ? statusTitle(c.status) :
              data.needsCheck || !data.recordApplied ? "Check against your records" : "No unmatched entries"}</small></div>
            {reviewed.includes(c.fingerprint) ? <span className={styles.ok}><CircleCheck size={16} />Reviewed</span> : <span className={styles.warning}><CircleAlert size={16} />Paused</span>}
            <Button disabled={!actions.individual} aria-label={"Review " + c.name} variant={differences(c).length ? "default" : "outline"}
              onClick={() => { setSelected(c); setVerified(reviewed.includes(c.fingerprint)) }}>Review</Button>
          </div>)}
          {!!count && <div><small>{actions.bulk ? `${actions.count} of ${count} reviewed` : "Bulk reopening unavailable"}</small>
            <Button disabled={!actions.openAll} onClick={() => setConfirm("all")}>Lift all pauses</Button></div>}
        </section>
        <small>{preserved} New customers cannot sign in for the first time until the last pause is lifted.</small>
      </>)}
    {selected && actions && <Drawer title={selected.name} dirty={verified !== reviewed.includes(selected.fingerprint)} close={close} footer={<>
      <Button variant="outline" onClick={close}>Cancel</Button>
      {actions.bulk && <Button variant="outline" disabled={!verified} onClick={() => {
        setReviewed([...new Set([...reviewed, selected.fingerprint])]); close()
      }}>Mark reviewed</Button>}
      <Button disabled={!verified} onClick={() => { setConfirm(selected); close() }}>Lift pause…</Button>
    </>}>
      <Evidence customer={selected} unmatched={differences(selected)} />
      <label className={styles.verify}><input type="checkbox" checked={verified} onChange={e => {
        setVerified(e.target.checked)
        if (!e.target.checked) setReviewed(reviewed.filter(x => x !== selected.fingerprint))
      }} />I verified this tenant and its access against current records and resolved any differences.</label>
    </Drawer>}
    {confirm && <Modal title={confirm === "all" ? count ? `Lift all ${count} pauses?` : "Lift the general pause?" : confirm === "check" ? waiting ? "Retry writing the access record?" : "Check the access record?" : "Lift this pause?"}
      description={confirm === "check" ? waiting ? "Customers can sign in again when the record is written, unless another pause remains." : "This applies stricter restrictions from the record." :
        !count ? "New customers can sign in for the first time, subject to the usual access checks." :
        "Eligible customers can sign in again and receive mail. " + preserved}
      onClose={() => setConfirm(null)} isBusy={busy} footer={<>
        <Button variant="outline" disabled={busy} onClick={() => setConfirm(null)}>Cancel</Button>
        <Button disabled={busy} onClick={() => void submit(confirm)}>{busy ? "Saving changes…" : confirm === "check" ? waiting ? "Retry write" : "Check record" : confirm === "all" && count ? "Lift all pauses" : "Lift pause"}</Button>
      </>}>
      {confirm !== "check" && (confirm === "all" ? data?.customers : [confirm])?.map(c => <p key={c.id}>{c.name}<small>{c.tenantId}</small></p>)}
    </Modal>}
    {help && <Modal title="Check the access record" description="A backup may predate a role change or revocation." dismissible onClose={() => setHelp(false)}
      footer={<Button onClick={() => setHelp(false)}>Close</Button>}>
      Compare tenant IDs, guests, people, roles and services with your latest trusted records. Former guest accounts cannot sign in.
      If the record is missing or damaged, ask the server administrator to apply the newest trusted copy in the deployment directory
      with <code>sudo ./access.sh use-record &lt;file&gt;</code>. Refresh the list after changes.
    </Modal>}
  </div>
}
