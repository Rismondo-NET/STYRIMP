import { SoftwareTopic, type SoftwareStatus } from "@/components/Software"
import FinishSetup from "@/components/FinishSetup"
import { deviceIssue, needsSetup, prioritize, type Setup } from "@/lib/partner-overview"
import type { CustomerListItem } from "@/types/customers"
import InventoryUpdate from "@/components/InventoryUpdate"
import { ChevronRight, CircleAlert, CircleCheck, CircleMinus, CircleX } from "lucide-react"
import { accessAttention } from "@/lib/overview-attention"
import type { CustomerAccessSummary } from "@/lib/access-requests"
import { OverviewAttention } from "@/components/AttentionList"
import PortalShell from "@/components/PortalShell"
import type { SwitcherCustomer } from "@/lib/customer-switcher"
import { cn } from "@/lib/utils"
import { buildOverview, overviewDate, type OverviewInput, type State } from "@/lib/overview"
import { buildLinks, canOrderLicenses, canChangeDevices } from "@/lib/navigation"
import { canManagePortalModules, customerCanView } from "@/lib/roles"
import type { MeResponse } from "@/types/modules"

type Props = Omit<OverviewInput, "audience" | "links" | "canRequest" | "canOrder"> & {
  variant: "customer" | "admin"
  me: MeResponse
  canRegisterDevices: boolean
  azureEnabled?: boolean
  billingEnabled?: boolean
  pricesEnabled?: boolean
  customerId?: string | null
  customers?: readonly (SwitcherCustomer & { licensesCommerceMode?: string | null })[]
  readAt?: string
  preview?: boolean
  setup?: Setup | null
  partnerCustomer?: CustomerListItem
  updatesUnavailable?: boolean
  access?: CustomerAccessSummary | null
  softwareFixture?: SoftwareStatus
}

const stateIcons = { ok: CircleCheck, attention: CircleAlert, error: CircleX, neutral: CircleMinus }
const stateNames = { ok: "In order", attention: "Needs attention", error: "Problem", neutral: "Information" }

function StateIcon({ state }: { state: State }) {
  const Icon = stateIcons[state]
  return <Icon className={cn("state-icon", state === "ok" && "is-ok", state === "attention" && "is-attention", state === "error" && "is-error")} role="img" aria-label={stateNames[state]} />
}

export default function OverviewView({ variant, me, canRegisterDevices, customerId, customers, readAt, preview = false, softwareFixture, access, setup, partnerCustomer, updatesUnavailable, ...data }: Props) {
  const links = buildLinks({ variant, roles: me.roles, customerId, preview })
  if (variant !== "admin" || !me.roles.includes("Partner.Admin")) links.customer = links.overview
  const canRequest = canChangeDevices(me.roles)
  const commerceMode = (variant === "admin" ? customers?.find((customer) => customer.id === customerId) : me.customer)?.licensesCommerceMode
  const commerce = variant === "admin" ? me.roles.includes("Partner.Admin") : customerCanView(me.roles, "licenses")
  const canOrder = commerce && canOrderLicenses({ roles: me.roles, licensesEnabled: data.licensesEnabled, commerceMode })
  const scopeId = variant === "admin" ? customerId : me.customerId
  const overview = buildOverview({ ...data, readAt, scopeId, moduleSettings: variant === "customer" && canManagePortalModules(me.roles) ? links.settings : undefined, partnerAdmin: variant === "admin" && me.roles.includes("Partner.Admin"), audience: variant === "admin" ? "partner" : "customer", canRequest, canOrder, canRegisterDevices, links,
    views: { licenses: commerce, devices: customerCanView(me.roles, "devices") } })

  // The same identity as in the alerts of the other pages, so one that was silenced there stays silent here.
  // License alerts get theirs while they are built, because they are built again as time passes.
  const attention = overview.attention.map((item) => item.id.startsWith("update:") || item.id === "access-recovery" || item.live ? item : { ...item, id: `${scopeId}:${item.id}` })

  const partnerAdmin = variant === "admin" && me.roles.includes("Partner.Admin")
  if (partnerAdmin) {
    if (updatesUnavailable) attention.push({ id: "updates-unavailable", state: "error", transient: true,
      text: "Could not check for platform updates. Open Platform updates to try again.", href: links.updates, action: "Review updates" })
    if (access) attention.push(...accessAttention(access, { variant, roles: me.roles, preview }, readAt))
    else if (access === null || (partnerCustomer && !access)) attention.push({ id: "access-unavailable", state: "error", transient: true,
      text: "Access requests could not be loaded. Open the list to try again.", href: links.accessRequests, action: "Open access requests" })
  }

  const starting = partnerAdmin && setup && needsSetup(setup)
  const scope = { variant, roles: me.roles, customerId, preview }
  if (variant === "admin" && partnerCustomer) attention.push(...deviceIssue(partnerCustomer, scope))
  prioritize(attention, readAt)
  const customerName = customers?.find(c => c.id === scopeId)?.name
  const software = scopeId && (!preview || softwareFixture) && (!starting || setup?.synced) ? scopeId : undefined
  const actions = overview.actions.filter(item => !partnerAdmin || starting || item.href !== links.licenses)
  return <PortalShell software={software ? { id: software, partner: variant === "admin", fixture: softwareFixture,
    href: partnerAdmin ? links.customer + "#software" : undefined } : undefined}
     allCustomers={partnerAdmin} variant={variant} active="overview" me={me} licensesEnabled={data.licensesEnabled} azureEnabled={data.azureEnabled} billingEnabled={data.billingEnabled} pricesEnabled={data.pricesEnabled} changesEnabled={data.changesEnabled} autopilotEnabled={data.autopilotEnabled} customerId={customerId} customers={customers} attention={{ items: attention, readAt }} preview={preview}>
    <div className="overview">
      <div className="portal-page-title">
        <div><h1>Overview</h1>
          {variant === "admin" && customerName && <p>{customerName}{!partnerAdmin && " · Device operator"}</p>}
        </div>
        {canOrder && !starting ? <a className="ui-button ui-button-default ui-button-size-default" href={links.licenses}>New order...</a> : null}
      </div>
      {partnerAdmin && setup !== undefined && <FinishSetup setup={setup} scope={scope} customers={customers ?? []} complete={false} />}
      {variant === "admin" && <OverviewAttention items={attention} hideEmpty={Boolean(starting || setup === null)} />}
      {(!starting || setup?.synced) && <ul className="overview-standing" aria-label="Services at a glance">
        {overview.standing.map((item) => <li key={item.topic}>
          <StateIcon state={item.state} />
          <span>{item.topic}</span>
          {item.href ? <a href={item.href} aria-label={`${item.topic}: ${item.headline}`}>{item.headline}</a> : <strong>{item.headline}</strong>}
          <span>{item.proof}
            {variant === "customer" && item.topic === "Licenses" && data.licensesEnabled && <InventoryUpdate customerId={scopeId} area="licenses" at={data.licenseSync?.licensesLastSyncSuccessAt} preview={preview} />}
            {item.topic === "Autopilot" && data.autopilotEnabled !== false && <>
              {data.devices.data?.syncedAt && <> · Synced {overviewDate(data.devices.data.syncedAt)}</>}
              {variant === "customer" && <InventoryUpdate customerId={scopeId} area="devices" at={data.devices.data?.syncedAt} preview={preview} />}
            </>}
          </span>
        </li>)}
        <SoftwareTopic />
      </ul>}
      {variant === "customer" && <OverviewAttention items={attention} />}
      {!partnerAdmin && (overview.show.services || overview.show.activity) ? <div className="overview-columns">
        {overview.show.services ? <section className="overview-panel" aria-labelledby="services-title">
          <div className="overview-panel-title"><h2 id="services-title">Your services</h2>{overview.licensesAsOf ? <span className="overview-note">Synced {overview.licensesAsOf}</span> : null}{variant === "admin" || data.licensesEnabled ? <a className="summary-link" href={links.subscriptions}>All services</a> : null}</div>
          {overview.services.length ? <ul className="overview-rows">
            {overview.services.map((item) => <li key={item.id} className="overview-row"><span>{item.name}</span><span className="overview-row-end">{item.amount}</span></li>)}
          </ul> : <p className="overview-empty">{overview.servicesEmpty}</p>}
        </section> : null}
        {overview.show.activity ? <section className="overview-panel" aria-labelledby="activity-title">
          <div className="overview-panel-title"><h2 id="activity-title">Recent activity</h2><span className="overview-note">Vienna time</span></div>
          {overview.activity.length ? <ul className="overview-rows">
            {overview.activity.map((item) => <li key={item.id} className="overview-row"><StateIcon state={item.state} /><span>{item.text}</span><time className="overview-row-end" dateTime={item.at}>{overviewDate(item.at)}</time></li>)}
          </ul> : <p className="overview-empty">{overview.activityEmpty}</p>}
        </section> : null}
      </div> : null}
      {actions.length ? <section className="overview-panel" aria-labelledby="actions-title">
        <div className="overview-panel-title"><h2 id="actions-title">Quick actions</h2></div>
        <ul className="overview-rows">
          {actions.map((item) => <li key={item.label}><a className="overview-row-link" href={item.href}><ChevronRight aria-hidden="true" />{item.label}</a></li>)}
        </ul>
      </section> : null}
    </div>
  </PortalShell>
}
