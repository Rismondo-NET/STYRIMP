import { SoftwareTopic, type SoftwareStatus } from "@/components/Software"
import InventoryUpdate from "@/components/InventoryUpdate"
import { ChevronRight, CircleAlert, CircleCheck, CircleMinus, CircleX } from "lucide-react"
import { accessAttention } from "@/lib/overview-attention"
import type { SignInCustomer } from "@/lib/access-requests"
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
  customerId?: string | null
  customers?: readonly (SwitcherCustomer & { licensesCommerceMode?: string | null })[]
  readAt?: string
  preview?: boolean
  access?: SignInCustomer | null
  softwareFixture?: SoftwareStatus
}

const stateIcons = { ok: CircleCheck, attention: CircleAlert, error: CircleX, neutral: CircleMinus }
const stateNames = { ok: "In order", attention: "Needs attention", error: "Problem", neutral: "Information" }

function StateIcon({ state }: { state: State }) {
  const Icon = stateIcons[state]
  return <Icon className={cn("state-icon", state === "ok" && "is-ok", state === "attention" && "is-attention", state === "error" && "is-error")} role="img" aria-label={stateNames[state]} />
}

export default function OverviewView({ variant, me, canRegisterDevices, customerId, customers, readAt, preview = false, softwareFixture, access, ...data }: Props) {
  const links = buildLinks({ variant, roles: me.roles, customerId, preview })
  if (variant !== "admin" || !me.roles.includes("Partner.Admin")) links.customer = links.overview
  const canRequest = canChangeDevices(me.roles)
  const commerceMode = (variant === "admin" ? customers?.find((customer) => customer.id === customerId) : me.customer)?.licensesCommerceMode
  const commerce = variant === "admin" ? me.roles.includes("Partner.Admin") : customerCanView(me.roles, "licenses")
  const canOrder = commerce && canOrderLicenses({ roles: me.roles, licensesEnabled: data.licensesEnabled, commerceMode })
  const overview = buildOverview({ ...data, readAt, moduleSettings: variant === "customer" && canManagePortalModules(me.roles) ? links.settings : undefined, partnerAdmin: variant === "admin" && me.roles.includes("Partner.Admin"), audience: variant === "admin" ? "partner" : "customer", canRequest, canOrder, canRegisterDevices, links,
    views: { licenses: commerce, devices: customerCanView(me.roles, "devices") } })

  // The same identity as in the alerts of the other pages, so one that was silenced there stays silent here.
  const scopeId = variant === "admin" ? customerId : me.customerId
  const attention = overview.attention.map((item) => item.id.startsWith("update:") ? item : { ...item, id: `${scopeId}:${item.id}` })

  if (variant === "admin" && me.roles.includes("Partner.Admin")) {
    if (access) attention.push(...accessAttention(access, { variant, roles: me.roles, preview }, readAt))
    else if (access === null) attention.push({ id: "access-unavailable", state: "error", transient: true,
      text: "Access requests could not be loaded. Open the list to try again.", href: links.accessRequests, action: "Open access requests" })
  }

  return <PortalShell variant={variant} active="overview" me={me} licensesEnabled={data.licensesEnabled} azureEnabled={data.azureEnabled} billingEnabled={data.billingEnabled} autopilotEnabled={data.autopilotEnabled} customerId={customerId} customers={customers} attention={{ items: attention, readAt }} preview={preview}>
    <div className="overview">
      <div className="portal-page-title">
        <div><h1>Overview</h1></div>
        {canOrder ? <a className="ui-button ui-button-default ui-button-size-default" href={links.licenses}>New order...</a> : null}
      </div>
      <ul className="overview-standing" aria-label="Services at a glance">
        {overview.standing.map((item) => <li key={item.topic}>
          <StateIcon state={item.state} />
          <span>{item.topic}</span>
          {item.href ? <a href={item.href}>{item.headline}</a> : <strong>{item.headline}</strong>}
          <span>{item.proof}
            {item.topic === "Licenses" && data.licensesEnabled && <InventoryUpdate customerId={scopeId} admin={variant === "admin"} area="licenses" at={data.licenseSync?.licensesLastSyncSuccessAt} preview={preview} />}
            {item.topic === "Autopilot" && data.autopilotEnabled !== false && <>
              {data.devices.data?.syncedAt && <> · Synced {overviewDate(data.devices.data.syncedAt)}</>}
              <InventoryUpdate customerId={scopeId} admin={variant === "admin"} area="devices" at={data.devices.data?.syncedAt} preview={preview} />
            </>}
          </span>
        </li>)}
        {scopeId && (!preview || softwareFixture) ? <SoftwareTopic id={scopeId} partner={variant === "admin"} fixture={softwareFixture}
          href={variant === "admin" && me.roles.includes("Partner.Admin") ? links.customer + "#software" : undefined} /> : null}
      </ul>
      <OverviewAttention items={attention} />
      {overview.show.services || overview.show.activity ? <div className="overview-columns">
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
      {overview.actions.length ? <section className="overview-panel" aria-labelledby="actions-title">
        <div className="overview-panel-title"><h2 id="actions-title">Quick actions</h2></div>
        <ul className="overview-rows">
          {overview.actions.map((item) => <li key={item.label}><a className="overview-row-link" href={item.href}><ChevronRight aria-hidden="true" />{item.label}</a></li>)}
        </ul>
      </section> : null}
    </div>
  </PortalShell>
}
