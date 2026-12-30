"use client"

import { useEffect, useRef, useState } from "react"
import { useQuery } from "@tanstack/react-query"
import CustomerAppDialog from "@/components/client-secrets/CustomerAppDialog"
import appStyles from "@/components/client-secrets/CustomerAppDialog.module.css"
import { Building2 } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import { CopyValue } from "@/components/inventory/InventoryTable"
import { formatDate } from "@/lib/datetime"
import type { ClientSecretsResponse } from "@/types/client-secrets"
import SettingsNav from "@/components/SettingsNav"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { buildLinks } from "@/lib/navigation"
import { consentAddress, signInPath, read, post, type SignInCustomer, type SignInSettings } from "@/lib/access-requests"
import { sourceLink } from "@/lib/source"
import styles from "@/components/GeneralSettings.module.css"

const guestGuide = sourceLink(process.env.STYRIMP_VERSION || "").replace("/tree/", "/blob/") + "/docs/GUEST-ISOLATION.md"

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
  const { data, error, refetch } = useSettings(request)
  const [selected, select] = useState<SignInCustomer>()
  const [guests, setGuests] = useState<boolean>()
  const [busy, setBusy] = useState(false)
  const saving = useRef(false)
  const [notice, setNotice] = useState<{ text: string; failed?: boolean }>()
  const noticeRef = useRef<HTMLParagraphElement>(null)
  // A switch that can no longer be used cannot take the focus back from the dialog.
  useEffect(() => {
    if (notice && !busy && document.activeElement === document.body) noticeRef.current?.focus()
  }, [notice, busy])
  function save(customer: SignInCustomer) {
    return change("/" + customer.id, { expectedEnabled: customer.enabled, enabled: !customer.enabled, expectedApproved: customer.approved },
      `Customer sign-in turned ${customer.enabled ? "off" : "on"} for ${customer.name}.`)
  }
  async function change(path: string, body: object, done: string) {
    if (saving.current) return
    saving.current = true
    setBusy(true)
    setNotice(undefined)
    const fail = (text: string) => setNotice({ text, failed: true })
    try {
      const response = await post(request, signInPath + path, body)
      if (response.status === 403) fail("Access denied. Sign in as a partner administrator.")
      else if (response.status === 409) {
        const reason = path === "/new-guests" ? await response.json().catch(() => null) : null
        fail(reason?.message ?? "The setting, approvals or availability changed. Check the latest details before trying again.")
      }
      else if (response.ok) setNotice({ text: done })
      else throw new Error()
    } catch {
      fail("Could not confirm the change. Check the latest setting before trying again.")
    } finally {
      await refetch()
      select(undefined)
      setGuests(undefined)
      saving.current = false
      setBusy(false)
    }
  }
  // Guests of a suspended or paused customer are refused.
  const withGuests = data?.customers.filter(c => c.guests > c.suspendedGuests && c.status === "active" && !c.paused) ?? []
  const guestCount = withGuests.reduce((sum, c) => sum + c.guests - c.suspendedGuests, 0)
  const configured = data?.configured && app?.configured && !app.unreadable
  const state = (c: SignInCustomer) => c.status !== "active" ? "Suspended" : c.paused ? "Paused" : c.enabled ? "On" : "Off"
  const affected = selected && selected.status === "active" && !selected.paused && data?.configured ? selected.approved : 0
  return <div className={styles.page}>
    <header className="portal-page-title"><h1 className="page-heading">Customer sign-in</h1></header>
    <SettingsNav active="customerSignIn" preview={preview} />
    <p>Customers can use their own Microsoft Entra accounts to request portal access. A partner administrator must approve each person and assign one role.</p>
    {notice && <p ref={noticeRef} tabIndex={-1} className={`notice-banner notice-banner-${notice.failed ? "error" : "info"}`}
      role={notice.failed ? "alert" : "status"}>{notice.text}</p>}
    {error ? <ReadProblem error={error} retry={refetch} /> : !data ? <p role="status">Checking customer sign-in…</p> : <>
      {data.paused && <p className="notice-banner notice-banner-warning">Customer access is paused after a restore. <a className="summary-link" href={links.recovery}>Open access recovery</a></p>}
      <section className={styles.panel}>
        <h2>{configured ? "STYRIMP - Customer Portal configured" : "Set up customer sign-in"}</h2>
        <div className={styles.section}>
          {!app || app.unreadable ? <p role="alert" className="notice-banner notice-banner-warning">{app?.unreadable
            ? <>STYRIMP - Customer Portal settings cannot be read. Check the original encryption key, restore the credential backup, or <a className="summary-link" href={links.clientSecrets + (preview ? "?state=unreadable" : "") + "#customer-app-entry"}>remove the app</a> and set it up again.</>
            : "Could not read the app settings. Reload this page or check App registrations."}</p>
          : app.configured !== data.configured ? <p role="alert">App settings changed. Reload this page before continuing.</p>
          : <>
            {configured ? <>
              <div className={appStyles.address}><span>Client ID <code>{app.clientId}</code></span> {app.clientId && <CopyValue value={app.clientId} label="STYRIMP - Customer Portal client ID" />}</div>
              <p>Expiry date · {formatDate(app.expiresAt, "Not recorded")}</p>
              <p>First turn on sign-in for the customer below. Then send the consent link to their administrator. Review each request and assign a role in STYRIMP.</p>
            </> : <p>Register a separate Microsoft Entra app, then check and save its details here. Guest access stays unchanged.</p>}
            {secrets?.rotationEnabled ? <div className={styles.actions}>
              <Button onClick={() => edit(true)}>{configured ? "Manage app" : "Set up customer app"}</Button>
              {configured && <a className="summary-link" href={links.clientSecrets + (preview ? "?state=configured" : "") + "#customer-app-entry"}>Manage expiry and removal</a>}
            </div> : <p>Configure encrypted storage before saving an app.</p>}
          </>}
        </div>
      </section>
      <section className={styles.panel}>
        <h2>Guest access</h2>
        <p><a className="summary-link" href={guestLink()}>Review guests</a> to suspend or reinstate one person in STYRIMP. This does not change access to anything else in your directory.</p>
        <label className={styles.toggle}>
          <span>New guests<small id="new-guests-hint">{data.newGuests
            ? "A guest of your directory with a customer role in Entra gets access at the first sign-in, without approval here."
            : "Guests who have not signed in yet are refused, even with a customer role in Entra. Guests who already have access keep it."}</small></span>
          <input type="checkbox" role="switch" className="customers-switch" aria-label="New guests" aria-describedby="new-guests-hint" checked={data.newGuests}
            disabled={busy || (!data.newGuests && data.paused)} onChange={() => setGuests(!data.newGuests)} />
        </label>
        {guestCount > 0 && <div className={styles.section}>
          <p><strong>{guestCount === 1 ? "1 guest of 1 customer still signs in" : `${guestCount} guests of ${withGuests.length} customer${withGuests.length === 1 ? "" : "s"} still sign in`} through your directory.</strong> STYRIMP
            checks their customer, role and modules on every request. It has not checked what else they can open in your directory.</p>
          <p>Move them to customer sign-in when you approve their request, or <a className="summary-link" href={guestGuide} target="_blank" rel="noreferrer">restrict guest access in Entra</a>.</p>
        </div>}
      </section>
      <section className={styles.panel}>
        <h2>Sign-in by customer</h2>
        <div className={styles.section}>
          <p>{configured ? "Turning sign-in off keeps decisions and does not restore guest access automatically." : "You can turn sign-in on once STYRIMP - Customer Portal is configured. Turning it off always works."}</p>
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
            cell: c => <input type="checkbox" className="customers-switch" role="switch" aria-label={`Customer sign-in for ${c.name}`}
              disabled={busy || (!c.enabled && (!configured || c.status !== "active" || c.paused))}
              checked={c.enabled} onChange={() => select(c)} /> },
          { key: "pending", label: "Pending", width: 135, min: 100, max: 250, text: c => String(c.pending), sort: c => c.pending },
          { key: "approved", label: "Approved", width: 145, min: 110, max: 250, text: c => String(c.approved), sort: c => c.approved },
          { key: "guests", label: "Guests", width: 120, min: 90, max: 250, text: c => String(c.guests), sort: c => c.guests,
            cell: c => <a className="summary-link" href={guestLink(c.id)} aria-label={`Review guests of ${c.name}`}>{c.guests}{c.suspendedGuests > 0 && ` · ${c.suspendedGuests} suspended`}</a> },
        ]}
        details={c => {
          const consent = configured && consentAddress(tenants.get(c.id), app?.clientId)
          return <>
            <p>{c.status === "active" ? "Active" : "Suspended"}{c.paused && " · Paused after restore"}</p>
            <p>Sign-in {c.enabled ? "on" : "off"} · {c.pending} pending · {c.approved} approved · <a className="summary-link" href={guestLink(c.id)}>{c.guests} guests ({c.suspendedGuests} suspended)</a></p>
            {configured && (consent ? <>
              <p>Administrator consent link{!c.enabled && ". Turn on sign-in before sending this link."}</p>
              <div className={appStyles.address}><code>{consent}</code><CopyValue value={consent} label={`consent link for ${c.name}`} /></div>
            </> : <p>Consent link unavailable. Check the tenant ID and reload this page.</p>)}
            <a className="summary-link" href={links.accessRequests}>Review access requests</a>
          </>
        }} />}
    </>}
    {editing && app && <CustomerAppDialog app={app} redirects={redirects} request={request} close={() => edit(false)}
      saved={status => {
        setSecrets(status)
        edit(false)
        setNotice({ text: "STYRIMP - Customer Portal saved." })
        void refetch()
      }} />}
    {guests !== undefined && <Modal title={`Turn ${guests ? "on" : "off"} new guests?`}
      description={guests ? "Anyone you invite to your directory with a customer role gets access at the first sign-in. If Partner Center knows the organisation, this can also add the customer."
        : "Guests who have not signed in to STYRIMP yet are refused, even with a customer role in Entra. Staff are not affected."}
      onClose={() => setGuests(undefined)} isBusy={busy} footer={<>
        <Button variant="outline" disabled={busy} onClick={() => setGuests(undefined)}>Cancel</Button>
        <Button disabled={busy} onClick={() => change("/new-guests", { expectedEnabled: !guests, enabled: guests }, `New guests turned ${guests ? "on" : "off"}.`)}>
          {busy ? "Saving setting…" : guests ? "Turn on new guests" : "Turn off new guests"}
        </Button>
      </>}>
      <p>Guests who already have access keep it. To suspend one person in STYRIMP, choose Review guests.</p>
    </Modal>}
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
