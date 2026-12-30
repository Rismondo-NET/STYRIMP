"use client"

import ModuleAccessHint from "@/components/ModuleAccessHint"
import { useRequestList } from "@/lib/use-request-list"
import { useState } from "react"
import { useSearchParams } from "next/navigation"
import { Button } from "@/components/ui/button"
import RequestsTable, { type RequestSender } from "@/components/licenses/RequestsTable"
import RequestDialog from "@/components/licenses/RequestDialog"
import { formatDateTime } from "@/lib/datetime"
import { customerCanView, outsideRole } from "@/lib/roles"
import type { SwitcherCustomer } from "@/lib/customer-switcher"
import { labels, PlanSubscriptions, Status, type Draft, type Plan } from "./AzureControls"
import styles from "./Azure.module.css"
import { ADMIN_PREFIX } from "@/lib/navigation"
import { useRetryWait } from "@/components/useRetryWait"

export type Inventory = { inventoryReadAt: string | null; inventoryStale: boolean; plans: Plan[] | null }

function Empty({ title, text }: { title: string; text: React.ReactNode }) {
  return <div className="empty-panel" role="status"><p className="empty-panel-title">{title}</p><p className="empty-panel-copy">{text}</p></div>
}

function Disabled({ roles }: { roles: readonly string[] }) {
  const inRole = customerCanView(roles, "licenses")
  return !inRole ? <Empty title="Azure subscriptions are not available" text={outsideRole} /> : <Empty title="Azure subscriptions are not enabled" text={<ModuleAccessHint roles={roles} />} />
}

function LoadError({ href, status, wait }: { href: string; status?: number; wait?: { seconds: number; until: number } }) {
  // Reloading while Partner Center asks to wait would only be refused again.
  const lock = useRetryWait(status === 429 ? wait : undefined)
  const message = status === 429 ? "Partner Center is busy. Try again in a few minutes."
    : status === 404 ? "Partner Center could not find the plan. Check the latest license sync with your partner."
    : status === 403 ? "Access is unavailable. Check the customer’s status."
    : "Azure subscriptions could not be loaded. Try again in a few minutes."
  return <div className="notice-banner notice-banner-error" role="alert">{message} {lock.waiting
    ? <button type="button" className="summary-link" disabled>{lock.label}</button>
    : <a className="summary-link" href={href}>Reload page</a>}</div>
}

function EmptyPlan({ plan }: { plan: Plan }) {
  const name = plan.friendlyName?.trim() || "Azure plan"
  return <section className="autopilot-table-region" aria-labelledby={`plan-${plan.id}`}>
    <div className="azure-plan-heading">
      <div>
        <h2 id={`plan-${plan.id}`}>{name} <Status value={plan.status} /></h2>
        <span className="table-secondary-text">Plan ID <code className="detail-mono">{plan.id}</code></span>
      </div>
      <span className="field-helper-text">Subscriptions read <time dateTime={plan.readAt}>{formatDateTime(plan.readAt)}</time></span>
    </div>
    <Empty title="No subscriptions under this plan" text="If you expected a subscription, check the plan in Partner Center with your partner administrator." />
  </section>
}

function PlanInventory({ userId, inventory, admin, request }: { userId: string; inventory: Inventory; admin: boolean; request?: (draft: Draft) => void }) {
  const { plans, inventoryReadAt, inventoryStale } = inventory
  const syncHint = admin ? "Run a sync on the Licenses page." : "Ask your partner to sync the license inventory."
  if (!inventoryReadAt || !plans) return <Empty title="Azure plans have not been checked yet" text={syncHint} />
  const count = plans.reduce((sum, plan) => sum + plan.subscriptions.length, 0)

  return <>
    {inventoryStale ? <div className="notice-banner notice-banner-warning" role="status">The stored plan inventory may be out of date. {syncHint}</div> : null}
    <div className="azure-plan-heading">
      <div className="autopilot-stats" role="status">
        {plans.length > 0 ? <>
          <span><b>{plans.length}</b> {plans.length === 1 ? "Azure plan" : "Azure plans"}</span>
          <span><b>{count}</b> {count === 1 ? "subscription" : "subscriptions"}</span>
        </> : null}
        <span>Plan inventory synced <time dateTime={inventoryReadAt}>{formatDateTime(inventoryReadAt)}</time></span>
      </div>
      {request && (plans.length
        ? <Button onClick={() => request({ type: "azure_subscription_create" })}>Request subscription</Button>
        : <Button onClick={() => request({ type: "azure_plan_create" })}>Request Azure plan</Button>)}
    </div>
    {count > 0 && <PlanSubscriptions userId={userId} plans={plans} request={request} />}
    {plans.length ? plans.filter(plan => !plan.subscriptions.length).map(plan => <EmptyPlan key={plan.id} plan={plan} />)
      : <Empty title="No Azure plan in the latest inventory" text={request ? "Request an Azure plan to get started." : syncHint} />}
  </>
}

export type WorkspaceProps = {
  userId: string
  tabs?: React.ReactNode
  customerId: string
  roles: readonly string[]
  commerceMode?: string | null
  customers?: readonly SwitcherCustomer[]
  access?: "enabled" | "disabled" | "unavailable"
}

type Props = WorkspaceProps & {
  inventory?: Inventory | null
  status?: number
  /** For a 429: the time Partner Center asked to wait. */
  wait?: { seconds: number; until: number }
  send?: RequestSender
}

export default function AzureWorkspace({ userId, tabs, customerId, customers, access, roles, commerceMode, inventory, status, wait, send }: Props) {
  const [draft, setDraft] = useState<Draft | null>(null)
  const [name, setName] = useState("")
  const [note, setNote] = useState("")
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [notice, setNotice] = useState("")
  const requestId = useSearchParams()?.get("requestId")
  const admin = Boolean(customers)
  const href = admin ? `${ADMIN_PREFIX}/azure?customerId=${encodeURIComponent(customerId)}` : "/azure"
  const disabled = access === "disabled" || (!admin && status === 403)
  const audience = admin ? "admin" : "customer"
  const { server, view, setView } = useRequestList({ audience, customerId, azure: true, requestId, send,
    enabled: !disabled && access !== "unavailable" })
  const canRequest = (commerceMode === "approval_required" || commerceMode === "self_service") &&
    (admin ? roles.includes("Partner.Admin") : roles.includes("Customer.Admin") || roles.includes("Customer.LicenseManager"))

  function open(next: Draft) {
    setDraft(next)
    setName("")
    setNote("")
    setError("")
    setNotice("")
  }

  async function submit() {
    if (!draft || busy) return
    setBusy(true)
    setError("")
    try {
      const response = await (send ?? fetch)(`/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(customerId)}/azure/actions`, {
        method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ actionType: draft.type, targetAzureSubscriptionName: name.trim() || null,
          confirmationNote: note.trim() || null, partnerCenterSubscriptionId: draft.subscription?.id }),
      })
      const data = await response.json()
      if (!response.ok) {
        setError(data?.message || "The request could not be saved. Check the details and try again.")
        return
      }
      if (!data?.id || data.customerId !== customerId || data.actionType !== draft.type) throw new Error()
      await server.refresh()
      setNotice("Request submitted.")
      setDraft(null)
      window.dispatchEvent(new Event("requests-changed"))
    } catch {
      setError("Submission could not be confirmed. Check the request list before trying again.")
    } finally {
      setBusy(false)
    }
  }

  return <div className={`portal-page-stack azure-page ${styles.workspace}`}>
    <header className="autopilot-page-header">
      <div>
        <h1 className="page-heading">Azure subscriptions</h1>
        <p className="table-secondary-text">STYRIMP records requests locally. A partner administrator makes the change in Partner Center and marks the request completed here.</p>
      </div>
    </header>
    {tabs}
    {notice && <div className="notice-banner notice-banner-success" role="status">{notice} <a className="summary-link" href="#requests">View requests</a></div>}
    {disabled ? <Disabled roles={roles} /> : !inventory ? <LoadError href={href} status={status} wait={wait} />
      : <PlanInventory key={JSON.stringify([userId, customerId])} userId={userId} inventory={inventory} admin={admin} request={canRequest ? open : undefined} />}
    {!disabled && access !== "unavailable" && <RequestsTable userId={userId} key={requestId} requestId={requestId}
      audience={audience} azure embedded server={server} view={view} onView={setView} onChange={() => setNotice("")} send={send} />}
    {draft && <RequestDialog title={labels[draft.type]} submit={commerceMode === "approval_required" ? "Submit for approval" : "Submit request"}
      busy={busy} disabled={draft.type === "azure_subscription_create" && !name.trim()} onClose={() => setDraft(null)} onSubmit={() => void submit()}>
      {draft.subscription && <p>{labels[draft.type]} for <strong>{draft.subscription.friendlyName}</strong>?
        <span className="table-secondary-text detail-mono">{draft.subscription.id}</span></p>}
      {draft.type === "azure_subscription_create" && <label><span className="field-label">Subscription name</span>
        <input className="ui-input" type="text" required autoFocus value={name} onChange={event => setName(event.target.value)} maxLength={256} />
      </label>}
      <label><span className="field-label">Note (optional)</span>
        <textarea className="ui-textarea" value={note} onChange={event => setNote(event.target.value)} maxLength={2000} />
      </label>
      {error && <p role="alert" className="field-error-text">{error}</p>}
    </RequestDialog>}
  </div>
}
