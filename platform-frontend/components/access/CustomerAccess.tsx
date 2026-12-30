"use client"

import { CopyValue } from "@/components/inventory/InventoryTable"
import { consentAddress, type SignInCustomer } from "@/lib/access-requests"
import { formatDateTime } from "@/lib/datetime"
import { buildConsoleLinks } from "@/lib/navigation"
import { ReadProblem, useSettings, useSignInChanges } from "./SignInSwitch"
import styles from "./CustomerAccess.module.css"

function Activity({ customer: c }: { customer: SignInCustomer }) {
  return <>
    <div><span>Administrator consent</span>Not verified</div>
    <div><span>Last sign-in attempt seen</span>{formatDateTime(c.lastSignInSeen, c.lastSignInSeen === null ? "Not seen yet" : "Unknown")}</div>
    <div><span>Successful portal sign-in</span>Not recorded</div>
    <div><span>Last request seen</span>{formatDateTime(c.lastRequestSeen, c.lastRequestSeen === null ? "Not seen yet" : "Unknown")}</div>
    {(c.lastSignInSeen || c.lastRequestSeen) && <p className="table-secondary-text">May be from an earlier app. Attempts include requests for access.</p>}
  </>
}

export function DrawerAccess({ id, request }: { id: string; request: typeof fetch }) {
  const { data, error, refetch } = useSettings(request)
  const c = data?.customers.find(row => row.id === id)
  if (error) return <ReadProblem error={error} retry={refetch} />
  if (!c) return <p>Customer sign-in · {data ? "Unknown" : "Checking access…"}</p>
  const methods = [c.hasGuestAccounts && "MSP guest", c.hasCustomerAccounts && "Customer account"].filter(Boolean)
  return <>
    <div><span>Customer sign-in</span>{c.enabled ? "On" : "Off"} · {c.pending} pending</div>
    <div><span>Account sources in use</span>{methods.join(", ") || "Unknown"}</div>
    <Activity customer={c} />
  </>
}

export function CustomerAccess({ id, tenant, request, preview }: {
  id: string; tenant: string; request: typeof fetch; preview?: boolean
}) {
  const { data, error, refetch, toggle, feedback } = useSignInChanges(request)
  const links = buildConsoleLinks({ variant: "admin", roles: ["Partner.Admin"], customerId: id, preview })
  if (error) return <>{feedback}<ReadProblem error={error} retry={refetch} /></>
  if (!data) return <p role="status">Checking customer sign-in…</p>
  const c = data.customers.find(row => row.id === id)
  if (!c) return <p role="alert">Customer unavailable. Reload the customer list.</p>
  const problem = !data.configured && data.appProblem === "storage" ? "Encrypted storage is unavailable."
    : data.appProblem === "unreadable" ? "STYRIMP - Customer Portal settings cannot be read."
    : !data.configured || !data.clientId ? "STYRIMP - Customer Portal is not set up." : null
  const consent = c.enabled && data.configured && consentAddress(tenant, data.clientId)
  return <>
    {feedback}
    <label className={styles.switchRow}>
      <span><strong>{c.enabled ? "On" : "Off"}</strong> · {c.approved} approved · {c.pending} pending</span>
      {toggle(c, !problem)}
    </label>
    {problem && <p>{problem} <a className="summary-link" href={links.customerSignIn}>Set up in Settings</a></p>}
    {c.paused && <p>Access paused after a restore. <a className="summary-link" href={links.recovery}>Review access</a></p>}
    <div className={styles.facts}>
      <div><span>Tenant ID</span><code>{tenant}</code><CopyValue value={tenant} label="tenant ID" /></div>
      <div><span>App client ID</span>{data.clientId ? <><code>{data.clientId}</code><CopyValue value={data.clientId} label="app client ID" /></> : "Unknown"}</div>
      <Activity customer={c} />
    </div>
    <div className={styles.actions}>
      <a className="summary-link" href={links.accessRequests}>Manage access</a>
      <a className="summary-link" href={links.guests}>Guests ({c.guests})</a>
      {consent && <CopyValue value={consent} label="consent link" showLabel />}
    </div>
    {!c.enabled ? <p className="table-secondary-text">Turn on sign-in first to copy the consent link.</p>
      : !consent && !problem ? <p>Check the tenant ID and app client ID to get a consent link.</p> : null}
  </>
}
