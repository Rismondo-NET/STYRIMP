import { useState } from "react"
import { Cloud } from "lucide-react"
import { InventoryTable, CopyValue, type Column } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { formatDateTime } from "@/lib/datetime"
import { statusCategories } from "@/lib/inventory-table"

type Subscription = { id: string; friendlyName: string; status: string }
export type Plan = { id: string; friendlyName: string | null; status: string | null; readAt: string; subscriptions: Subscription[] }
type Row = { id: string; plan: Plan; subscription: Subscription }

export const labels = {
  azure_plan_create: "Request Azure plan", azure_subscription_create: "Request subscription",
  cancel: "Request cancellation", suspend: "Request suspension", reactivate: "Request reactivation",
}
export type Draft = { type: keyof typeof labels; subscription?: Subscription }

function statusLabel(value: string | null) {
  const status = value?.trim().toLowerCase() || "unknown"
  return status.charAt(0).toUpperCase() + status.slice(1).replaceAll("_", " ")
}

export function Status({ value }: { value: string | null }) {
  const status = value?.trim().toLowerCase() || "unknown"
  const variant = status === "active" ? "success" : ["suspended", "pending"].includes(status) ? "pending" : "neutral"
  return <Badge variant={variant}>{statusLabel(value)}</Badge>
}

/** A row offers the first action only, the details offer all of them. */
function SubscriptionActions({ subscription, request, first }: { subscription: Subscription; request: (draft: Draft) => void; first?: boolean }) {
  const state = subscription.status.trim().toLowerCase()
  if (state !== "active" && state !== "suspended") return null
  const change = state === "active" ? "suspend" : "reactivate"
  return <>
    <Button variant="outline" size="sm" onClick={() => request({ type: change, subscription })}>{labels[change]}</Button>
    {!first && state === "active" && <Button variant="ghost" size="sm" onClick={() => request({ type: "cancel", subscription })}>{labels.cancel}</Button>}
  </>
}

const planName = (plan: Plan) => plan.friendlyName?.trim() || "Azure plan"
const facts: Column<Row>[] = [
  { key: "name", label: "Subscription", width: 310, min: 180, max: 680, text: row => row.subscription.friendlyName },
  { key: "status", label: "Status", width: 110, min: 90, max: 300, text: row => statusLabel(row.subscription.status),
    cell: row => <Status value={row.subscription.status} /> },
  { key: "plan", label: "Plan", width: 180, min: 110, max: 440, text: row => planName(row.plan) },
  { key: "subscriptionId", label: "Subscription ID", width: 260, min: 140, max: 460, text: row => row.subscription.id },
  { key: "planId", label: "Plan ID", width: 260, min: 110, max: 460, text: row => row.plan.id },
  { key: "read", label: "Read", width: 170, min: 110, max: 340, text: row => formatDateTime(row.plan.readAt), sort: row => Date.parse(row.plan.readAt) },
]

export function PlanSubscriptions({ userId, plans, request }: { userId: string; plans: Plan[]; request?: (draft: Draft) => void }) {
  const [search, setSearch] = useState("")
  const [view, setView] = useState("")
  const [selected, setSelected] = useState("")
  const planId = plans.length > 1 && plans.some(plan => plan.id === selected) ? selected : ""
  // Always defined, so a saved layout with this column survives a customer without requests.
  const columns: Column<Row>[] = [...facts, { key: "actions", label: "Actions", width: 190, min: 130, max: 420, sortable: false, text: () => "",
    cell: ({ subscription }) => request && ["active", "suspended"].includes(subscription.status.trim().toLowerCase())
      ? <SubscriptionActions subscription={subscription} request={request} first /> : "—" }]
  const defaults = { keys: ["name", "status", "plan", ...(request ? ["actions"] : [])], widths: {}, height: 56 }
  const options = Object.fromEntries(plans.filter(plan => plan.subscriptions.length).map(plan => [plan.id, plans.some(other => other !== plan && planName(other) === planName(plan))
    ? `${planName(plan)} (${plan.id})` : planName(plan)]))
  const all = plans.flatMap(plan => plan.subscriptions.map(subscription => ({ plan, subscription, id: JSON.stringify([plan.id, subscription.id]) })))
  const needle = search.trim().toLowerCase()
  const matching = all.filter(({ plan, subscription }) => (!planId || plan.id === planId) &&
    [subscription.friendlyName, subscription.id, planName(plan), plan.id].some(value => value.toLowerCase().includes(needle)))
  const { rows, ...category } = statusCategories(all, matching, row => statusLabel(row.subscription.status), view)
  return <InventoryTable selectable={false} noun="Azure subscriptions" label="Azure subscriptions" storageKey={`styrimp:inventory:azure${request ? "" : "-view"}:${userId}`}
    rows={rows} columns={columns} defaults={defaults}
    category={{ ...category, label: "Subscription status", change: setView }}
    filters={plans.length > 1 ? [{ label: "Plan", value: planId, options: { "": "All plans", ...options }, change: setSelected }] : []}
    search={search} placeholder="Subscription, plan or ID" onSearch={setSearch}
    clear={() => { setSearch(""); setView(""); setSelected("") }}
    identity={({ subscription }) => ({ icon: <Cloud size={22} aria-hidden="true" />, copy: subscription.id,
      secondary: <Match text={subscription.id} query={search} /> })}
    empty={<div className="empty-panel" role="status">No subscriptions match. Try another status or clear the filters.</div>}
    details={row => <>
      {facts.slice(1).map(column => <div key={column.key}><span>{column.label}</span>{column.text(row)}
        {column.key === "subscriptionId" && <CopyValue label={column.label} value={row.subscription.id} />}
        {column.key === "planId" && <CopyValue label={column.label} value={row.plan.id} />}
      </div>)}
      <div><span>Plan status</span><Status value={row.plan.status} /></div>
    </>}
    actions={({ subscription }, close) => request && <SubscriptionActions subscription={subscription} request={draft => { close(); request(draft) }} />} />
}
