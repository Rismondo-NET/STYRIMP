"use client"

import { useState, type FormEvent, type ReactNode } from "react"
import { Copy, KeyRound } from "lucide-react"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import SettingsNav from "@/components/SettingsNav"
import { formatDateTime } from "@/lib/datetime"
import { credentialExpiry, credentialLifetimes, credentialState, type CertificateCredential } from "@/lib/certificate"
import { credentialPermissions, customerLabels, hasCustomerAccess, matchingCustomers, permissionGroups, permissionLabels, type ApiCustomer } from "@/lib/api-access"
import styles from "./ApiAccess.module.css"

const base = "/api/v1/admin/certificate/credentials"

type Dialog = "create" | "token" | { row: CertificateCredential; action: "revoke" | "delete" } | null

type Grants = NonNullable<ReturnType<typeof credentialPermissions>>
type CreateProps = {
  customers: ApiCustomer[] | null
  busy: boolean
  alert: ReactNode
  close: () => void
  create: (event: FormEvent<HTMLFormElement>, grants: Grants) => void
}

function toggle(items: string[], id: string) {
  return items.includes(id) ? items.filter(value => value !== id) : [...items, id]
}

function CreateCredential({ customers, busy, alert, close, create }: CreateProps) {
  const [name, setName] = useState("")
  const [permissions, setPermissions] = useState<string[]>([])
  const [selected, setSelected] = useState(true)
  const [ids, setIds] = useState<string[]>([])
  const [search, setSearch] = useState("")
  const grants = credentialPermissions(permissions, selected, ids)
  const matches = matchingCustomers(customers ?? [], search)
  const hint = !permissions.length ? "Choose at least one permission." : !grants ? "Select at least one customer."
    : !name.trim() ? "Enter a name." : ""

  return <Modal title="Create credential" description="To change permissions later, create a new credential." dismissible isBusy={busy} onClose={close}
    footer={<Button form="create-credential" type="submit" disabled={busy || !!hint}>Create credential</Button>}>
    <form className="certificate-form" id="create-credential" onSubmit={event => {
      event.preventDefault()
      if (grants && !hint) create(event, grants)
    }}>
      <div className={styles.fields}>
        <label>Name<input name="name" className="ui-input" required maxLength={100} value={name}
          onChange={event => setName(event.target.value)} placeholder="Service name" /></label>
        <label>Expires<select name="lifetime" className="ui-input" defaultValue="0">
          {credentialLifetimes.map(({ days, label }) => <option key={days} value={days}>{label}</option>)}
        </select></label>
      </div>
      {permissionGroups.map(([title, group]) => <fieldset key={title} className={styles.options}>
        <legend>{title}</legend>
        {group.map(([action, label]) => <label key={action}>
          <input type="checkbox" checked={permissions.includes(action)} onChange={() => setPermissions(toggle(permissions, action))} />
          {label}
        </label>)}
      </fieldset>)}
      {hasCustomerAccess(permissions) && <fieldset className={styles.scope}>
        <legend>Customers</legend>
        <div className={styles.options}>
          <label><input type="radio" name="scope" checked={!selected} onChange={() => setSelected(false)} />All customers</label>
          <label><input type="radio" name="scope" checked={selected} onChange={() => setSelected(true)} />Selected customers</label>
        </div>
        {!selected ? <p>Includes customers added in the future.</p>
          : !customers ? <p>Customers could not be loaded. Reload the page.</p>
          : !customers.length ? <p>No customers yet. Add a customer to select it here.</p>
          : <>
            <input className="ui-input" type="search" aria-label="Search customers" placeholder="Search customers"
              value={search} onChange={event => setSearch(event.target.value)}
              onKeyDown={event => { if (event.key === "Enter") event.preventDefault() }} />
            <div className={styles.customers}>
              {matches.map(customer => <label key={customer.id}>
                <input type="checkbox" checked={ids.includes(customer.id)} onChange={() => setIds(toggle(ids, customer.id))} />
                <span>{customer.name}<small>Tenant {customer.tenantId}</small></span>
              </label>)}
              {!matches.length && <p>No matching customers. Try another name or tenant ID.</p>}
            </div>
            <p role="status">{ids.length} selected</p>
          </>}
      </fieldset>}
      {hint && <div className="field-helper-text">{hint}</div>}
      {alert}
    </form>
  </Modal>
}

type ApiAccessProps = {
  initial: CertificateCredential[] | null
  customers: ApiCustomer[] | null
  preview?: boolean
  referenceTime?: number
}

export default function ApiAccess({ initial, customers, preview = false, referenceTime }: ApiAccessProps) {
  const [rows, setRows] = useState(initial)
  const [now, setNow] = useState(referenceTime ?? Date.now)
  const [dialog, setDialog] = useState<Dialog>(null)
  const [secret, setSecret] = useState("")
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [copied, setCopied] = useState(false)

  function open(next: Dialog) {
    if (!preview) setNow(Date.now())
    setDialog(next)
  }

  function close() {
    setDialog(null)
    setSecret("")
    setError("")
    setCopied(false)
  }

  async function create(event: FormEvent<HTMLFormElement>, grants: Grants) {
    if (busy || !rows) return
    const values = new FormData(event.currentTarget)
    const input = {
      ...grants, name: String(values.get("name")).trim(),
      expiresAt: credentialExpiry(Number(values.get("lifetime")), preview ? now : Date.now()),
    }
    setError("")
    setBusy(true)
    try {
      const response = preview ? null : await fetch(base, {
        method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(input), cache: "no-store",
      })
      const data = response ? await response.json() : {
        credential: { ...input, id: crypto.randomUUID(), lastUsedAt: null, revokedAt: null },
        token: "Preview only. This credential cannot be used.",
      }
      if (!data.token || !data.credential) { setError(data.message || "Check the name and permissions."); return }
      setRows([data.credential, ...rows])
      setSecret(data.token)
      setDialog("token")
    } catch { setError("Creation could not be confirmed. Reload the page and revoke any credential you could not save.") }
    finally { setBusy(false) }
  }

  async function end(row: CertificateCredential, action: "revoke" | "delete") {
    if (busy || !rows) return
    setError("")
    setBusy(true)
    try {
      const response = preview ? null : await fetch(`${base}/${row.id}${action === "delete" ? "/record" : ""}`, { method: "DELETE", cache: "no-store" })
      const gone = action === "delete" && (!response || response.ok || response.status === 404)
      if (!gone && response && !response.ok) {
        const data = await response.json().catch(() => null)
        setError(data?.message || `The credential could not be ${action}d. Reload the page and try again.`)
        return
      }
      if (gone) setRows(rows.filter(r => r.id !== row.id))
      else {
        const revoked = response ? await response.json() : { ...row, revokedAt: new Date(now).toISOString() }
        setRows(rows.map(r => r.id === row.id ? revoked : r))
      }
      close()
    } catch { setError("The result could not be confirmed. Reload the page and try again.") }
    finally { setBusy(false) }
  }

  const alert = error && <p className="notice-banner notice-banner-error" role="alert">{error}</p>

  return <div className="portal-page-stack certificate-page">
    <header className="portal-page-title"><h1>API access</h1></header>
    <SettingsNav active="api" preview={preview} />
    {!rows && <div role="status" className="notice-banner notice-banner-error">Credentials could not be loaded. Reload the page.</div>}
    <section className="overview-panel">
      <div className="update-summary">
        <div><h2>API credentials</h2><p>Give a service read access or let it replace the console certificate. All times are Vienna time.</p></div>
        <Button onClick={() => open("create")} disabled={!rows}><KeyRound size={16} />Create credential</Button>
      </div>
      {rows?.map(row => {
        const state = credentialState(row, now)
        const scope = customerLabels(row, customers)
        return <div key={row.id} className="certificate-line">
          <div className={styles.summary}><strong>{row.name}</strong>
            <div>{permissionLabels(row).join(" · ")}</div>
            {scope && <p>{scope}</p>}
            <p>{row.revokedAt ? "Revoked " + formatDateTime(row.revokedAt) : !row.expiresAt ? "Does not expire" : (state === "expired" ? "Expired " : "Expires ") + formatDateTime(row.expiresAt)}</p>
            <small>{row.lastUsedAt ? "Last used " + formatDateTime(row.lastUsedAt) : "Never used"}</small>
          </div>
          {state === "active"
            ? <Button variant="outline" onClick={() => open({ row, action: "revoke" })} aria-label={`Revoke ${row.name}`}>Revoke</Button>
            : <Button variant="outline" onClick={() => open({ row, action: "delete" })} aria-label={`Delete ${row.name}`}>Delete</Button>}
        </div>
      })}
      {rows?.length === 0 && <p className="certificate-line">No credentials yet. Create one to connect a service.</p>}
    </section>
    {dialog === "create" && <CreateCredential customers={customers} busy={busy} alert={alert} close={close} create={create} />}
    {dialog === "token" && <Modal title="Save credential" description="This token is shown only once. Store it in the other service before closing." onClose={close}
      footer={<><Button variant="outline" onClick={close}>Close dialog</Button>
        <Button onClick={async () => {
          try { await navigator.clipboard.writeText(secret); setCopied(true); setError("") }
          catch { setError("Copy the token manually from the field above.") }
        }}><Copy size={16} />{copied ? "Token copied" : "Copy token"}</Button></>}>
      <textarea className="ui-input" rows={4} readOnly aria-label="API token" value={secret} onFocus={e => e.currentTarget.select()} />
      {alert}
    </Modal>}
    {dialog && typeof dialog === "object" && <Modal title={dialog.action === "revoke" ? "Revoke credential" : "Delete credential"}
      description={dialog.action === "revoke" ? "The service loses access immediately. Accepted deployments can still finish." : "This removes the entry from the list. Activity keeps the record of it."}
      onClose={close} isBusy={busy} footer={<><Button variant="outline" disabled={busy} onClick={close}>Keep credential</Button>
        <Button variant="destructive" disabled={busy} onClick={() => void end(dialog.row, dialog.action)}>{dialog.action === "revoke" ? "Revoke credential" : "Delete credential"}</Button></>}>
      <strong>{dialog.row.name}</strong>{alert}
    </Modal>}
  </div>
}
