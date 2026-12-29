"use client"

import ModuleAccessHint from "@/components/ModuleAccessHint"
import { useRequestList } from "@/lib/use-request-list"
import { useState } from "react"
import { useSearchParams } from "next/navigation"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import RequestsTable, { type RequestSender } from "@/components/licenses/RequestsTable"
import RequestDialog from "@/components/licenses/RequestDialog"
import { formatDateTime } from "@/lib/datetime"
import { customerCanView, outsideRole } from "@/lib/roles"
import type { LicenseCommerceActionSummary } from "@/types/customers"
import type { SwitcherCustomer } from "@/lib/customer-switcher"
import { SubscriptionId } from "./AzureControls"
import styles from "./Azure.module.css"

type Subscription = { id: string; friendlyName: string; status: string }
type Plan = { id: string; friendlyName: string | null; status: string | null; readAt: string; subscriptions: Subscription[] }
export type Inventory = { inventoryReadAt: string | null; inventoryStale: boolean; plans: Plan[] | null }

function Status({ value }: { value: string | null }) {
  const status = value?.trim().toLowerCase() || "unknown"
  const variant = status === "active" ? "success" : ["suspended", "pending"].includes(status) ? "pending" : "neutral"
  return <Badge variant={variant}>{status.charAt(0).toUpperCase() + status.slice(1).replaceAll("_", " ")}</Badge>
}

function Empty({ title, text }: { title: string; text: React.ReactNode }) {
  return <div className="empty-panel" role="status"><p className="empty-panel-title">{title}</p><p className="empty-panel-copy">{text}</p></div>
}

function Disabled({ roles }: { roles: readonly string[] }) {
  const inRole = customerCanView(roles, "licenses")
  return !inRole ? <Empty title="Azure subscriptions are not available" text={outsideRole} /> : <Empty title="Azure subscriptions are not enabled" text={<ModuleAccessHint roles={roles} />} />
}

function LoadError({ href, status }: { href: string; status?: number }) {
  const message = status === 429 ? "Partner Center is busy. Try again in a few minutes."
    : status === 404 ? "Partner Center could not find the plan. Check the latest license sync with your partner."
    : status === 403 ? "Access is unavailable. Check the customer’s status."
    : "Azure subscriptions could not be loaded. Try again in a few minutes."
  return <div className="notice-banner notice-banner-error" role="alert">{message} <a className="summary-link" href={href}>Reload page</a></div>
}

const labels = {
  azure_plan_create: "Request Azure plan", azure_subscription_create: "Request subscription",
  cancel: "Request cancellation", suspend: "Request suspension", reactivate: "Request reactivation",
}
type Draft = { type: keyof typeof labels; subscription?: Subscription }

function SubscriptionActions({ subscription, request }: { subscription: Subscription; request: (draft: Draft) => void }) {
  const state = subscription.status.trim().toLowerCase()
  if (state !== "active" && state !== "suspended") return null
  const change = state === "active" ? "suspend" : "reactivate"
  return <div className={styles.actions}>
    <Button variant="outline" size="sm" onClick={() => request({ type: change, subscription })}>{labels[change]}</Button>
    {state === "active" && <Button variant="ghost" size="sm" onClick={() => request({ type: "cancel", subscription })}>{labels.cancel}</Button>}
  </div>
}

function PlanSubscriptions({ plan, request }: { plan: Plan; request?: (draft: Draft) => void }) {
  const name = plan.friendlyName?.trim() || "Azure plan"
  return <section className="autopilot-table-region" aria-labelledby={`plan-${plan.id}`}>
    <div className="azure-plan-heading">
      <div>
        <h2 id={`plan-${plan.id}`}>{name} <Status value={plan.status} /></h2>
        <span className="table-secondary-text">Plan ID <code className="detail-mono">{plan.id}</code></span>
      </div>
      <span className="field-helper-text">Subscriptions read <time dateTime={plan.readAt}>{formatDateTime(plan.readAt)}</time></span>
    </div>
    {plan.subscriptions.length === 0
      ? <Empty title="No subscriptions under this plan" text="If you expected a subscription, check the plan in Partner Center with your partner administrator." />
      : <div className="table-wrap autopilot-table-wrap">
        <table className="ui-table azure-table" aria-label={`Subscriptions under ${name}`}>
          <thead><tr><th scope="col">Name</th><th scope="col">Subscription ID</th><th scope="col">Status</th>{request && <th scope="col">Actions</th>}</tr></thead>
          <tbody>{plan.subscriptions.map((subscription) => <tr key={subscription.id}>
            <td>{subscription.friendlyName}</td>
            <td><SubscriptionId name={subscription.friendlyName} id={subscription.id} /></td>
            <td><Status value={subscription.status} /></td>
            {request && <td><SubscriptionActions subscription={subscription} request={request} /></td>}
          </tr>)}</tbody>
        </table>
      </div>}
  </section>
}

function PlanInventory({ inventory, admin, request }: { inventory: Inventory; admin: boolean; request?: (draft: Draft) => void }) {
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
    {plans.length ? plans.map((plan) => <PlanSubscriptions key={plan.id} plan={plan} request={request} />)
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
  initialRequests?: LicenseCommerceActionSummary[] | null
  status?: number
  send?: RequestSender
}

export default function AzureWorkspace({ userId, tabs, customerId, customers, access, roles, commerceMode, inventory, initialRequests, status, send = fetch }: Props) {
  const [draft, setDraft] = useState<Draft | null>(null)
  const [name, setName] = useState("")
  const [note, setNote] = useState("")
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [notice, setNotice] = useState("")
  const requestId = useSearchParams()?.get("requestId")
  const admin = Boolean(customers)
  const href = admin ? `/admin/azure?customerId=${encodeURIComponent(customerId)}` : "/azure"
  const disabled = access === "disabled" || (!admin && status === 403)
  const [actions, setActions, loaded] = useRequestList(initialRequests, disabled || access === "unavailable" ? null :
    `/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(customerId)}/azure/actions`)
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
      const response = await send(`/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(customerId)}/azure/actions`, {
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
      setActions(current => [data, ...current])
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
    {disabled ? <Disabled roles={roles} /> : !inventory ? <LoadError href={href} status={status} />
      : <PlanInventory inventory={inventory} admin={admin} request={canRequest ? open : undefined} />}
    {!disabled && access !== "unavailable" && <>
      {!loaded && <div className="notice-banner notice-banner-error" role="alert">Request history could not be loaded. <a className="summary-link" href={href}>Reload page</a></div>}
      {(loaded || actions.length > 0) && <RequestsTable userId={userId} key={requestId} requestId={requestId} audience={admin ? "admin" : "customer"} azure actions={actions} updateRequests={update => { setNotice(""); setActions(update) }} send={send} />}
    </>}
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
