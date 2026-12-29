"use client"

import { useState } from "react"
import { useQuery } from "@tanstack/react-query"
import CustomerAppDialog from "@/components/client-secrets/CustomerAppDialog"
import appStyles from "@/components/client-secrets/CustomerAppDialog.module.css"
import { CopyValue } from "@/components/inventory/InventoryTable"
import { formatDate } from "@/lib/datetime"
import type { ClientSecretsResponse } from "@/types/client-secrets"
import SettingsNav from "@/components/SettingsNav"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { buildLinks } from "@/lib/navigation"
import { signInPath, read, post, type SignInCustomer, type SignInSettings } from "@/lib/access-requests"
import styles from "@/components/GeneralSettings.module.css"

export function useSettings(request: typeof fetch) {
  return useQuery({ queryKey: ["customer-sign-in"], retry: false, refetchOnWindowFocus: false,
    queryFn: ({ signal }) => read<SignInSettings>(request, "", signal) })
}

export function MissingApp({ href }: { href: string }) {
  return <p>Customer sign-in is off. <a className="summary-link" href={href}>Set up customer sign-in</a></p>
}

export function ReadProblem({ error, retry }: { error: Error; retry: () => void }) {
  return <div role="alert" className="notice-banner notice-banner-error">{error.message === "denied"
    ? "Only partner administrators can review customer sign-in. Sign in with an administrator account."
    : <>Could not load customer access. Check your connection. <Button variant="outline" onClick={retry}>Try again</Button></>}</div>
}

export default function CustomerSignIn({ request = fetch, preview = false, initial, redirects }: {
  request?: typeof fetch; preview?: boolean; initial: ClientSecretsResponse | null; redirects: string[]
}) {
  const [secrets, setSecrets] = useState(initial)
  const [editing, edit] = useState(false)
  const app = secrets?.credentials.find(row => row.key === "CUSTOMER_PORTAL_CLIENT_SECRET")
  const links = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview })
  const { data, error, refetch } = useSettings(request)
  const [selected, select] = useState<SignInCustomer>()
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState("")
  async function save(customer: SignInCustomer) {
    if (busy) return
    setBusy(true)
    setNotice("")
    try {
      const response = await post(request, signInPath + "/" + customer.id, {
        expectedEnabled: customer.enabled, enabled: !customer.enabled, expectedApproved: customer.approved,
      })
      if (response.status === 403) setNotice("Access denied. Sign in as a partner administrator.")
      else if (response.status === 409) setNotice("The setting, approvals or availability changed. Check the latest details before trying again.")
      else if (response.ok) setNotice(`Customer sign-in turned ${customer.enabled ? "off" : "on"} for ${customer.name}.`)
      else throw new Error()
    } catch {
      setNotice("Could not confirm the change. Check the latest setting before trying again.")
    } finally {
      await refetch()
      select(undefined)
      setBusy(false)
    }
  }
  const configured = data?.configured && app?.configured && !app.unreadable
  const affected = selected && selected.status === "active" && !selected.paused && data?.configured ? selected.approved : 0
  return <div className={styles.page}>
    <header className="portal-page-title"><h1 className="page-heading">Customer sign-in</h1></header>
    <SettingsNav active="customerSignIn" preview={preview} />
    <p>Customers can use their own Microsoft Entra accounts to request portal access. A partner administrator must approve each person and assign one role.</p>
    {notice && <p className="notice-banner notice-banner-info" role="status">{notice}</p>}
    {error ? <ReadProblem error={error} retry={refetch} /> : !data ? <p role="status">Checking customer sign-in…</p> : <>
      {data.customers.some(c => c.paused) && <p className="notice-banner notice-banner-warning">Customer access is paused after a restore. <a className="summary-link" href={links.recovery}>Open access recovery</a></p>}
      <section className={styles.panel}>
        <h2>{configured ? "Customer app configured" : "Set up customer sign-in"}</h2>
        <div className={styles.section}>
          {!app || app.unreadable ? <p role="alert" className="notice-banner notice-banner-warning">{app?.unreadable
            ? <>The encrypted customer app cannot be read. Check the original encryption key, restore the credential backup, or <a className="summary-link" href={links.clientSecrets + (preview ? "?state=unreadable" : "") + "#customer-app-entry"}>remove the app</a> and set it up again.</>
            : "Could not read the app settings. Reload this page or check Client secrets."}</p>
          : app.configured !== data.configured ? <p role="alert">App settings changed. Reload this page before continuing.</p>
          : <>
            {configured ? <>
              <div className={appStyles.address}><span>Client ID <code>{app.clientId}</code></span> {app.clientId && <CopyValue value={app.clientId} label="customer app client ID" />}</div>
              <p>Expiry date · {formatDate(app.expiresAt, "Not recorded")}</p>
              <p>Replace the tenant ID in this address and send it to the customer’s administrator for consent. Then turn on sign-in below and approve the first request.</p>
              <div><code>https://login.microsoftonline.com/&lt;customer tenant ID&gt;/adminconsent?client_id={app.clientId}</code></div>
            </> : <p>Register a separate Microsoft Entra app, then check and save its details here. Guest access stays unchanged.</p>}
            {secrets?.rotationEnabled ? <div className={styles.actions}>
              <Button onClick={() => edit(true)}>{configured ? "Manage app" : "Set up customer app"}</Button>
              {configured && <a className="summary-link" href={links.clientSecrets + (preview ? "?state=configured" : "") + "#customer-app-entry"}>Manage expiry and removal</a>}
            </div> : <p>Configure encrypted storage before saving an app.</p>}
          </>}
        </div>
      </section>
      <section className={styles.panel}>
        <h2>Sign-in by customer</h2>
        <div className={styles.section}>
          <p>{configured ? "Turning sign-in off keeps decisions and does not restore guest access automatically." : "You can turn sign-in on once the customer app is configured. Turning it off always works."}</p>
          <a className="summary-link" href={links.accessRequests}>Review access requests ({data.pending} pending)</a>
        </div>
        {!data.customers.length && <p className={styles.note}>Add a customer before enabling sign-in.</p>}
        {data.customers.map(c => <label className={styles.toggle} key={c.id}>
          <span>{c.name}<small>{c.status === "active" ? "Active" : "Suspended"}{c.paused && " · Paused after restore"} · {c.enabled ? "On" : "Off"} · {c.pending} pending · {c.approved} approved</small></span>
          <input type="checkbox" className="customers-switch" role="switch" aria-label={`Customer sign-in for ${c.name}`}
            disabled={!c.enabled && (!configured || c.status !== "active" || c.paused)}
            checked={c.enabled} onChange={() => select(c)} />
        </label>)}
      </section>
    </>}
    {editing && app && <CustomerAppDialog app={app} redirects={redirects} request={request} close={() => edit(false)}
      saved={status => {
        setSecrets(status)
        edit(false)
        setNotice("Customer sign-in app saved.")
        void refetch()
      }} />}
    {selected && <Modal title={`Turn ${selected.enabled ? "off" : "on"} sign-in for ${selected.name}?`}
      description={selected.enabled ? `${affected} ${affected === 1 ? "person loses" : "people lose"} customer access. New requests stop.`
        : `${selected.approved} approved accounts can use the portal. New users must request access.`}
      onClose={() => select(undefined)} isBusy={busy} footer={<>
        <Button variant="outline" disabled={busy} onClick={() => select(undefined)}>Cancel</Button>
        <Button variant={selected.enabled ? "destructive" : "default"} disabled={busy} onClick={() => save(selected)}>
          {busy ? "Saving setting…" : selected.enabled ? "Turn off sign-in" : "Turn on sign-in"}
        </Button>
      </>}>
      <p>All decisions stay in place. Guest access is never restored automatically.</p>
    </Modal>}
  </div>
}
