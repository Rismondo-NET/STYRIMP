"use client"

import { useState } from "react"
import { ReadProblem, useSignInChanges } from "./SignInSwitch"
import CustomerAppDialog from "@/components/client-secrets/CustomerAppDialog"
import appStyles from "@/components/client-secrets/CustomerAppDialog.module.css"
import { Building2 } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import { CopyValue } from "@/components/inventory/InventoryTable"
import { formatDate } from "@/lib/datetime"
import type { ClientSecretsResponse } from "@/types/client-secrets"
import SettingsNav from "@/components/SettingsNav"
import { Button } from "@/components/ui/button"
import { buildLinks } from "@/lib/navigation"
import { consentAddress, type SignInCustomer } from "@/lib/access-requests"
import { sourceLink } from "@/lib/source"
import styles from "@/components/GeneralSettings.module.css"

export { ReadProblem, useSettings } from "./SignInSwitch"

const guestGuide = sourceLink(process.env.STYRIMP_VERSION || "").replace("/tree/", "/blob/") + "/docs/GUEST-ISOLATION.md"

export function MissingApp({ href }: { href: string }) {
  return <p>Customer sign-in is off. <a className="summary-link" href={href}>Set up customer sign-in</a></p>
}

export default function CustomerSignIn({ request = fetch, preview = false, initial, redirects, customers }: {
  customers: readonly { id: string; tenantId: string }[]
  request?: typeof fetch; preview?: boolean; initial: ClientSecretsResponse | null; redirects: string[]
}) {
  const [secrets, setSecrets] = useState(initial)
  const [editing, edit] = useState(false)
  const app = secrets?.credentials.find(row => row.key === "CUSTOMER_PORTAL_CLIENT_SECRET")
  const tenants = new Map(customers.map(c => [c.id, c.tenantId]))
  const links = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview })
  const guestLink = (customerId?: string) => buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview, customerId }).guests
  const { data, error, refetch, toggle, setNotice, feedback } = useSignInChanges(request)
  const guestCount = data?.customers.reduce((sum, c) => sum + c.guests, 0) ?? 0
  const configured = data?.configured && app?.configured && !app.unreadable && data.clientId === app.clientId
  const state = (c: SignInCustomer) => c.status !== "active" ? "Suspended" : c.paused ? "Paused" : c.enabled ? "On" : "Off"
  return <div className={styles.page}>
    <header className="portal-page-title"><h1 className="page-heading">Customer sign-in</h1></header>
    <SettingsNav active="customerSignIn" preview={preview} />
    <p>Customers must sign in as members of their own organisation with multifactor authentication. Guests cannot sign in. A partner administrator must approve each person and assign one role.</p>
    {feedback}
    {error ? <ReadProblem error={error} retry={refetch} /> : !data ? <p role="status">Checking customer sign-in…</p> : <>
      {data.paused && <p className="notice-banner notice-banner-warning">Customer access is paused after a restore. <a className="summary-link" href={links.recovery}>Open access recovery</a></p>}
      <section className={styles.panel}>
        <h2>{configured ? "STYRIMP - Customer Portal configured" : "Set up customer sign-in"}</h2>
        <div className={styles.section}>
          {!app || app.unreadable ? <p role="alert" className="notice-banner notice-banner-warning">{app?.unreadable
            ? app.replacement?.state === "unreadable" ? "App replacements cannot be read. Restore the credential backup or use SSH recovery."
            : <>STYRIMP - Customer Portal settings cannot be read. Check the original encryption key, restore the credential backup, or <a className="summary-link" href={links.clientSecrets + (preview ? "?state=unreadable" : "") + "#customer-app-entry"}>remove the app</a> and set it up again.</>
            : "Could not read the app settings. Reload this page or check App registrations."}</p>
          : app.configured !== data.configured || data.configured && app.clientId !== data.clientId ? <p role="alert">App settings changed. Reload this page before continuing.</p>
          : <>
            {configured ? <>
              <div className={appStyles.address}><span>Client ID <code>{app.clientId}</code></span> {app.clientId && <CopyValue value={app.clientId} label="STYRIMP - Customer Portal client ID" />}</div>
              <p>Expiry date · {formatDate(app.expiresAt, "Not recorded")}</p>
              <p>Review the app’s permissions, turn on sign-in for the customer and send their administrator the consent link. Verify consent in each customer directory. Review each request and assign a role in STYRIMP.</p>
            </> : <p>Register a separate Microsoft Entra app, then check and save its details here.</p>}
            {secrets?.rotationEnabled ? <div className={styles.actions}>
              <Button onClick={() => edit(true)}>{configured ? "Manage app" : "Set up customer app"}</Button>
              {configured && <a className="summary-link" href={links.clientSecrets + (preview ? "?state=configured" : "") + "#customer-app-entry"}>Manage app registration</a>}
            </div> : <p>Configure encrypted storage before saving an app.</p>}
          </>}
        </div>
      </section>
      {guestCount > 0 && <section className={styles.panel}>
        <h2>Former guest accounts</h2>
        <div className={styles.section}>
          <p>These people need to sign in through their organisation and get a role before they can use the portal.</p>
          <div className={styles.actions}>
            <a className="summary-link" href={guestLink()}>Review former guest accounts ({guestCount})</a>
            <a className="summary-link" href={guestGuide} target="_blank" rel="noreferrer">Retire guest accounts in Entra</a>
          </div>
        </div>
      </section>}
      <section className={styles.panel}>
        <h2>Sign-in by customer</h2>
        <div className={styles.section}>
          <p>{configured ? "Turning sign-in off keeps existing decisions." : "You can turn sign-in on once STYRIMP - Customer Portal is configured. Turning it off always works."}</p>
          <a className="summary-link" href={links.accessRequests}>Review access requests ({data.pending} pending)</a>
        </div>
        {!data.customers.length && <p className={styles.note}>Add a customer before enabling sign-in.</p>}
      </section>
      {!!data.customers.length && <SettingsInventory table="customer-sign-in" noun="customers" label="Sign-in by customer"
        category="Sign-in state" rows={data.customers} status={state} icon={<Building2 size={20} aria-hidden="true" />}
        secondary={c => c.status !== "active" && c.paused ? "Suspended · Paused after restore" : state(c)}
        columns={[
          { key: "customer", label: "Customer", width: 260, min: 140, max: 500, text: c => c.name },
          { key: "enabled", label: "Sign-in", width: 145, min: 110, max: 250, text: c => c.enabled ? "On" : "Off",
            cell: c => toggle(c, !!configured) },
          { key: "pending", label: "Pending", width: 135, min: 100, max: 250, text: c => String(c.pending), sort: c => c.pending },
          { key: "approved", label: "Approved", width: 145, min: 110, max: 250, text: c => String(c.approved), sort: c => c.approved },
        ]}
        details={c => {
          const consent = c.enabled && configured && consentAddress(tenants.get(c.id), data.clientId)
          return <>
            <p>{c.status === "active" ? "Active" : "Suspended"}{c.paused && " · Paused after restore"}</p>
            <p>Sign-in {c.enabled ? "on" : "off"} · {c.pending} pending · {c.approved} approved{c.guests > 0 && <> · <a className="summary-link" href={guestLink(c.id)}>{c.guests} former guest accounts</a></>}</p>
            {!c.enabled ? <p>Turn on sign-in first to copy the consent link.</p> : configured && (consent ? <>
              <p>Administrator consent · Not verified</p><p>Administrator consent link</p>
              <div className={appStyles.address}><code>{consent}</code><CopyValue value={consent} label={`consent link for ${c.name}`} /></div>
            </> : <p>Consent link unavailable. Check the tenant ID and reload this page.</p>)}
            <a className="summary-link" href={buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview, customerId: c.id }).accessRequests}>Review access requests</a>
          </>
        }} />}
    </>}
    {editing && app && <CustomerAppDialog app={app} apps={secrets!.credentials} redirects={redirects} request={request} close={() => edit(false)}
      saved={status => {
        setSecrets(status)
        edit(false)
        setNotice({ text: "STYRIMP - Customer Portal saved." })
        void refetch()
      }} />}
  </div>
}
