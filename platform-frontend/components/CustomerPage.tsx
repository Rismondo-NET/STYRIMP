"use client"

import EndService, { SuspensionEffects } from "./EndService"
import { CustomerAccess } from "./access/CustomerAccess"
import { FlytimpStatus } from "./FlytimpStatus"
import { SoftwareSummary, useSoftware } from "@/components/Software"
import { useEffect, useState, useTransition, type ReactNode } from "react"
import { useRouter } from "next/navigation"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import { ChevronLeft, UserRound } from "lucide-react"
import { CustomerPriceForm, pricesKey } from "@/components/billing/PricingSettings"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { count, percent, type Customer as Pricing, type Settings } from "@/lib/billing"
import { useBusy } from "@/lib/busy"
import { customerCondition, deviceSyncFailed, licenseSyncFailed, moduleKeys, moduleLabels, orderModes, portalAvailability, switchModule, visibleModules, type ModuleKey } from "@/lib/customers"
import { formatDateTime } from "@/lib/datetime"
import { endedMessage } from "@/lib/session-ended"
import { Busy, busyError } from "@/lib/retry-wait"
import { useRetryWait } from "@/components/useRetryWait"
import { buildConsoleLinks } from "@/lib/navigation"
import { CUSTOMER_ROLES } from "@/lib/roles"
import type { CustomerAutopilotPartnerCenterSyncResult, CustomerDetail, CustomerLicenseSubscriptionsSummary, CustomerSummary } from "@/types/customers"

export type SyncSchedule = { jobsEnabled: boolean; nextRunAt: string | null }
type Person = CustomerDetail["users"][number]
const sourceName = (user: Person) => user.accountSource === "guest" ? "Former guest" : user.accountSource === "customer" ? "Customer account" : "Unknown"
const approval = (user: Person) => user.accountSource === "guest"
  ? "No access"
  : user.approvalStatus ?? "Unknown"
const roleName = (user: Person) => Object.hasOwn(CUSTOMER_ROLES, user.role) ? CUSTOMER_ROLES[user.role as keyof typeof CUSTOMER_ROLES] : "Unknown"
const updates = (user: Person) => user.accountSource === "guest" ? "No updates" : !user.hasContactEmail ? "No email address for updates"
  : user.requestUpdatesEnabled ? "Receives request updates" : "Request updates are off"

type Notice = { refresh?: boolean; tone: "success" | "error" | "info"; message: string }
type Props = {
  detail: CustomerDetail
  /** Null when prices could not be read. */
  pricing: { settings: Settings; customer: Pricing } | null
  schedule: SyncSchedule | null
  request?: typeof fetch
  preview?: boolean
  /** Preview only: saving the prices fails with this text. */
  failPriceSave?: string
  /** The text for a customer that was just added, read by the server. */
  added?: string | false
}

function Panel({ id, title, note, wide, children }: { id?: string; title: string; note?: ReactNode; wide?: boolean; children: ReactNode }) {
  return <section id={id} className={wide ? "overview-panel customer-panel-wide" : "overview-panel"} aria-label={title}>
    <div className="overview-panel-title"><h2>{title}</h2>{note ? <span className="overview-note">{note}</span> : null}</div>
    <div className="customer-panel">{children}</div>
  </section>
}

function Switch({ label, detail, name, checked, disabled, onChange }: { label: string; detail: string; name: string; checked: boolean; disabled: boolean; onChange: (on: boolean) => void }) {
  return <label className="customers-toggle-row">
    <span><span className="customers-toggle-title">{label}</span><span className="table-secondary-text">{detail}</span></span>
    <input className="customers-switch" type="checkbox" role="switch" aria-label={name} checked={checked} disabled={disabled} onChange={(event) => onChange(event.target.checked)} />
  </label>
}

function Sync({ title, at, failed, facts, on, next, busy, running, blocked, wait, toggle, run }: {
  title: string; at?: string; failed: boolean; facts?: string; on: boolean; next: string
  busy: boolean; running: boolean; blocked: boolean; wait: { waiting: boolean; label: string }; toggle: (on: boolean) => void; run: () => void
}) {
  return <div className="customer-sync">
    <div className="customers-section-heading">
      <div><h3>{title}</h3>
        <p className="table-secondary-text">{at ? `Last synced ${formatDateTime(at)}` : "Never synced"}{facts ? ` · ${facts}` : ""}</p>
        {failed ? <p className="field-error-text">The last attempt failed. Try again, or check the client secret for Partner Center.</p> : null}</div>
      <Button type="button" variant="outline" size="sm" disabled={busy || blocked || wait.waiting} aria-label={`Sync ${title.toLowerCase()} now`} onClick={run}>{running ? "Syncing..." : wait.waiting ? wait.label : "Sync now"}</Button>
    </div>
    <Switch label="Keep up to date automatically" detail={`Checked every hour and when someone opens the page. ${next}`} name={`Keep ${title.toLowerCase()} up to date automatically`} checked={on} disabled={busy} onChange={toggle} />
  </div>
}

/** Everything that is set for one customer. */
export default function CustomerPage({ detail: initial, pricing: initialPricing, schedule, request = fetch, preview, failPriceSave, added }: Props) {
  const router = useRouter()
  const [{ customer, users }, setDetail] = useState(initial)
  const [priceRevision, resetPrices] = useState(0)
  const [priceConflict, setPriceConflict] = useState(false)
  const [pricing, setPricing] = useState(initialPricing)
  // An answer can get lost although the change was saved. What the server returns after every change is what counts.
  const [source, setSource] = useState(initial)
  if (!preview && source !== initial) {
    setSource(initial)
    setDetail(initial)
  }
  const [working, setWorking] = useState<string | null>(null)
  const [refreshing, startRefresh] = useTransition()
  const [notice, setNotice] = useState<Notice | null>(null)
  // Why saving the prices failed. It is shown at the prices form, not in the notice for the page.
  const [priceError, setPriceError] = useState("")
  const [ending, setEnding] = useState(false)
  const [confirming, setConfirming] = useState(false)
  // Partner Center asked to wait: a sync is pointless before that time.
  const wait = useRetryWait()
  const busy = working !== null || refreshing
  useBusy(busy)

  const id = encodeURIComponent(customer.id)
  const base = `/api/admin/customers/${id}`
  const links = buildConsoleLinks({ variant: "admin", roles: ["Partner.Admin"], customerId: customer.id, preview })
  const suspended = customer.status === "suspended"
  const software = useSoftware(customer.id, true, request)
  const status = software.isError ? null : software.data
  useEffect(() => {
    if (status?.linked !== undefined && window.location.hash === "#software") document.getElementById("software")?.scrollIntoView()
  }, [status?.linked, customer.id])
  const settings = links.flytimp + "&setup=1"
  const changeSoftware = (showToCustomer?: boolean) => run("software", async () => {
    try {
      if (showToCustomer === undefined) await send(software.path + "/refresh", "POST")
      else await send(software.path + "/visibility", "PUT", { showToCustomer })
    } finally {
      await software.refetch()
    }
    return showToCustomer === undefined ? "Software check finished." : "Software access updated."
  })
  const accessLabel = suspended ? "Reactivate customer" : "Suspend customer"
  const mode = orderModes[customer.licensesCommerceMode]
  const modules = visibleModules(customer.allowedModules)

  async function send<T>(path: string, method: string, body?: unknown): Promise<T> {
    const response = await request(path, { method, cache: "no-store", ...(body !== undefined && { headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }) })
      .catch(error => { throw error?.message === endedMessage ? error : new Error("Could not reach STYRIMP. Reload the page before trying again.") })
    const data = await response.json().catch(() => null)
    const text: unknown = data?.error?.message || data?.message
    if (response.status === 409 && path === `${base}/modules`) throw new Error("Someone changed these settings. Refresh this customer and review the saved values before trying again.")
    const busy = busyError(response, text)
    if (busy) throw busy
    if (!response.ok || !data) throw new Error((typeof text === "string" && text) || (path === `${base}/modules`
      ? "Could not confirm portal permissions. Refresh this customer before trying again."
      : "The result could not be confirmed. Reload the page before trying again."))
    return data
  }

  async function run(name: string, action: () => Promise<Notice | string>) {
    setWorking(name)
    setNotice(null)
    setPriceError("")
    try {
      const result = await action()
      setNotice(typeof result === "string" ? { tone: "success", message: result } : result)
    } catch (error) {
      const message = (error as Error).message
      if (error instanceof Busy && (name === "devices" || name === "licenses")) wait.set(error.retryAt)
      if (name === "prices") setPriceError(message)
      else setNotice({ tone: "error", refresh: name === "modules" || name === "refresh", message })
    } finally {
      setWorking(null)
      // The top bar and the other pages show these values too.
      if (!preview && name !== "modules" && name !== "refresh") startRefresh(() => router.refresh())
      // The bell reads its own summary. A sync or a switch can end an alert.
      if (!preview) window.dispatchEvent(new Event("requests-changed"))
    }
  }

  const apply = (summary: CustomerSummary) => setDetail((current) => ({ ...current, customer: { ...current.customer, ...summary } }))
  const change = (path: string, method: string, body: unknown, message: string) => run("save", async () => {
    const saved = await send<CustomerSummary>(path, method, body)
    apply(saved)
    if (saved.status !== customer.status) await software.refetch()
    return message
  })
  const reload = async () => setDetail(await send<CustomerDetail>(base, "GET"))

  function setModule(key: ModuleKey, on: boolean) {
    void run("modules", async () => {
      const saved = await send<CustomerSummary>(`${base}/modules`, "PATCH", {
        originalAllowedModules: customer.allowedModules, allowedModules: switchModule(customer.allowedModules, key, on),
      })
      if (saved.id !== customer.id || !Array.isArray(saved.allowedModules)) throw new Error("Could not confirm portal permissions. Refresh this customer.")
      apply(saved)
      return `${moduleLabels[key]} permission saved for ${customer.name}.`
    })
  }

  const syncDevices = () => run("devices", async () => {
    try {
      const result = await send<CustomerAutopilotPartnerCenterSyncResult>(`${base}/autopilot-partner-center-sync/run`, "POST")
      return `Synced ${count(result.syncedDeviceCount)} ${result.syncedDeviceCount === 1 ? "device" : "devices"} in ${count(result.deviceGroupCount)} ${result.deviceGroupCount === 1 ? "group" : "groups"}. ${count(result.syncEligibleDeviceCount)} with enough data to be moved.`
    } finally { await reload().catch(() => {}) }
  })
  const syncLicenses = () => run("licenses", async () => {
    try {
      const { outcome, totalSubscriptions } = await send<CustomerLicenseSubscriptionsSummary>(`/api/v1/admin/customers/${id}/licenses/sync/run`, "POST")
      if (outcome === "superseded") return { tone: "info", message: "A newer sync finished first. Its result is shown." }
      if (outcome !== "synced") return { tone: "error", message: "The result of the sync could not be read. Check the time of the last sync before you try again." }
      return `Synced ${count(totalSubscriptions)} ${totalSubscriptions === 1 ? "subscription" : "subscriptions"}.`
    } finally { await reload().catch(() => {}) }
  })

  const paused = !schedule ? "The schedule could not be read." : !schedule.jobsEnabled ? "Background jobs are off. Only checks on page open and focus are available."
    : customer.status !== "active" ? "Paused while the customer is suspended." : null
  const noDevices = !modules.includes("autopilot")

  return <div className="portal-page-stack customers-page">
    <div>
      <a className="summary-link customer-back" href={links.customers}><ChevronLeft aria-hidden="true" />All customers</a>
      <header className="autopilot-page-header">
        <div>
          <div className="customers-detail-heading"><h1 className="page-heading">{customer.name}</h1><Badge variant={customerCondition(customer.status)}>{customer.status.charAt(0).toUpperCase() + customer.status.slice(1)}</Badge></div>
          <p className="autopilot-stats"><span>Tenant <span className="detail-mono">{customer.tenantId}</span></span></p>
        </div>
        {customer.status === "active" || suspended ? <div className="autopilot-page-actions">
          {!preview && !suspended && <Button type="button" variant="outline" disabled={busy} onClick={() => router.push(links.customerReport)}>Preview report</Button>}
          <Button type="button" variant="outline" aria-haspopup="dialog" disabled={busy} onClick={() => setEnding(true)}>End service</Button>
          <Button type="button" variant="outline" className={suspended ? undefined : "customers-danger-action"} disabled={busy} onClick={() => setConfirming(true)}>{accessLabel}</Button>
        </div> : null}
      </header>
    </div>
    {added && customer.status === "active" && <p className="notice-banner notice-banner-info" role="status">{added} <a className="summary-link" href="#sync">Open sync</a></p>}
    {notice ? <p className={notice.tone === "success" ? "notice-banner notice-banner-success" : notice.tone === "info" ? "notice-banner notice-banner-info" : "notice-banner notice-banner-error"} role={notice.tone === "error" ? "alert" : "status"}>{notice.message}{" "}
      {notice.refresh && <Button variant="outline" disabled={busy} onClick={() => void run("refresh", async () => {
        await reload()
        return "Customer permissions and sync settings refreshed."
      })}>Refresh customer</Button>}</p> : null}
    {suspended ? <p className="notice-banner notice-banner-warning">Users of this customer cannot sign in. Settings can still be changed.</p> : null}

    <div className="customer-grid">
      <div className="customer-column">
        <Panel id="sign-in" title="Customer sign-in">
          <CustomerAccess id={customer.id} tenant={customer.tenantId} request={request} preview={preview} />
        </Panel>
        <Panel id="portal-access" title="Portal permissions">
          <p className="table-secondary-text">Each switch saves your permission immediately for this customer. Customers can turn off a permitted service.</p>
          <div className="customers-toggle-list">{moduleKeys.map((key) => <Switch key={key} label={moduleLabels[key]} detail={key === "change-requests" ? `${portalAvailability(customer, key)}. Lets people you give the right ask for users, licenses, mailboxes and groups.` : portalAvailability(customer, key)} name={`${moduleLabels[key]} access`}
            checked={modules.includes(key)} disabled={busy} onChange={(on) => setModule(key, on)} />)}
            <div className="customers-toggle-row">
              <span><span className="customers-toggle-title">Software deployment</span>
                <span className="table-secondary-text">{!status
                  ? software.isError ? "Could not load software access. Reload the page." : "Checking software access..."
                  : "Allow software reports in the customer portal."}
                  {status && !status.ready && <> <a className="summary-link" href={settings}>Set up in Settings</a></>}
                </span>
              </span>
              {status ? <input className="customers-switch" type="checkbox" role="switch" aria-label="Software deployment access"
                checked={!!status.showToCustomer} disabled={busy || (!status.showToCustomer && !status.ready)}
                onChange={event => void changeSoftware(event.target.checked)} />
                : <button type="button" disabled className="ui-button ui-button-outline" aria-label="Software deployment access">Unknown</button>}
            </div>
          </div>
        </Panel>
        {status && <Panel id="software" title="Software deployment">
          <FlytimpStatus data={status} active={customer.status === "active"} />
          {(status.readyReason || status.userErrorReason) && <p className="table-secondary-text">{status.readyReason || status.userErrorReason}</p>}
          {status.linked && <SoftwareSummary data={status} settings={settings} disabled={busy || suspended} refresh={() => void changeSoftware()} />}
        </Panel>}
      </div>
      <div className="customer-column">
        <Panel id="prices" title="Ordering and prices">
          <label className="customer-field"><span className="field-label">License requests</span>
            <select className="ui-input" value={customer.licensesCommerceMode} disabled={busy}
              onChange={(event) => void change(`${base}/licenses`, "PATCH", { commerceMode: event.target.value }, "License requests saved.")}>
              {Object.entries(orderModes).map(([key, { label }]) => <option key={key} value={key}>{label}</option>)}
            </select>
            {mode ? <span className="field-helper-text">{mode.detail}</span> : null}
          </label>
          {pricing ? <>
            <CustomerPriceForm key={pricesKey(pricing.customer) + ":" + priceRevision} close={() => {
              setPriceError("")
              if (priceConflict) {
                setPricing(initialPricing)
                setPriceConflict(false)
                setNotice(null)
              }
              resetPrices(value => value + 1)
            }} settings={pricing.settings} customer={pricing.customer} busy={busy}
              error={priceError} save={(values, submit) => void run("prices", async () => {
                if (failPriceSave) throw new Error(failPriceSave)
                if (!preview) {
                  try { await submit() }
                  catch (error) {
                    if ((error as { status?: number }).status === 409) {
                      setPriceConflict(true)
                      throw new Error("Prices changed. Choose Cancel to load the latest values, then review your changes.")
                    }
                    throw error
                  }
                }
                setPriceConflict(false)
                const { settings } = pricing
                setPricing({ settings, customer: { ...pricing.customer, ...values, effectiveMarket: values.market ?? settings.market, effectiveMarkup: values.markupPercent ?? settings.markupPercent,
                  effectiveAzureMarkup: values.azureMarkupPercent ?? settings.azureMarkupPercent ?? values.markupPercent ?? settings.markupPercent } })
                return "Prices saved."
              })} />
            <p className="table-secondary-text">In effect: {pricing.settings.countries[pricing.customer.effectiveMarket] ?? pricing.customer.effectiveMarket}, {pricing.customer.effectiveCurrency}, license markup {percent(pricing.customer.effectiveMarkup)}, Azure markup {percent(pricing.customer.effectiveAzureMarkup ?? null)}.
              {" "}<a className="summary-link" href={links.markup}>Compare all customers</a></p>
          </> : <p role="alert">Prices could not be loaded. Reload the page to try again.</p>}
        </Panel>
        <Panel id="sync" title="Sync with Partner Center">
          <Sync title="Devices" at={customer.autopilotPartnerCenterLastSyncedAt} failed={deviceSyncFailed(customer)} facts={`${count(customer.autopilotPartnerCenterDeviceCount)} stored, ${count(customer.autopilotPartnerCenterSyncEligibleDeviceCount)} with enough data to be moved`}
            on={customer.autopilotPartnerCenterSyncEnabled} next={paused ?? (noDevices ? "Paused while Devices is turned off for this customer." : "Reads devices and groups.")}
            busy={busy} running={working === "devices"} blocked={false} wait={wait} run={() => void syncDevices()}
            toggle={(enabled) => void change(base, "PATCH", { enabled }, `Automatic device sync is ${enabled ? "on" : "off"}.`)} />
          <Sync title="Licenses" at={customer.licensesLastSyncSuccessAt} failed={licenseSyncFailed(customer)}
            on={customer.licensesSyncEnabled} next={paused ?? (!modules.includes("licenses") ? "Paused while Licenses is turned off for this customer." : customer.licensesSyncEnabled && schedule?.nextRunAt ? `Next run ${formatDateTime(schedule.nextRunAt)}.` : "Reads subscriptions. Nothing is ordered.")}
            busy={busy} running={working === "licenses"} blocked={customer.status !== "active"} wait={wait} run={() => void syncLicenses()}
            toggle={(syncEnabled) => void change(`${base}/licenses`, "PATCH", { syncEnabled }, `Automatic license sync is ${syncEnabled ? "on" : "off"}.`)} />
        </Panel>
      </div>
      <Panel wide title="People" note={<a className="summary-link" href={links.accessRequests}>Access requests</a>}>
        {users.length === 0 ? <p className="table-secondary-text">No users yet. Approve each person and assign a role in Access requests.</p>
          : <SettingsInventory table="people" noun="people" label="Customer users" category="Last known role"
            rows={users.map(user => ({ ...user, id: user.userId }))} status={roleName}
            icon={<UserRound size={20} aria-hidden="true" />} secondary={user => user.email}
            columns={[
              { key: "name", label: "Name", width: 280, min: 140, max: 520, text: user => user.displayName || user.email },
              { key: "source", label: "Account source", width: 180, min: 125, max: 360, text: sourceName },
              { key: "approval", label: "Approval", width: 175, min: 120, max: 360, text: approval },
              { key: "role", label: "Last known role", width: 200, min: 130, max: 360, text: roleName },
              { key: "updates", label: "Request updates", width: 250, min: 140, max: 420, text: updates },
              { key: "email", label: "Email", width: 250, min: 140, max: 500, text: user => user.email },
            ]} keys={["name", "source", "role", "approval", "updates"]}
            details={user => <><p>{user.email}</p><p>{sourceName(user)} · {approval(user)}</p><a className="summary-link" href={links.accessRequests}>Manage access</a><p>Last known role · {roleName(user)}</p><p>{updates(user)}</p></>} />}
      </Panel>
    </div>

    {ending && <EndService customer={customer} links={links} request={request} jobsEnabled={schedule?.jobsEnabled}
      close={() => setEnding(false)} changeStatus={() => { setEnding(false); setConfirming(true) }} />}

    {confirming ? <Modal title={accessLabel} description={customer.name} isBusy={busy} onClose={() => setConfirming(false)}
      footer={<><Button variant="ghost" disabled={busy} onClick={() => setConfirming(false)}>Cancel</Button>
        <Button variant={suspended ? "default" : "destructive"} disabled={busy} onClick={() => void change(suspended ? `/api/v1/admin/customers/${id}/reactivate` : `${base}/suspend`, "POST", undefined,
          suspended ? "Customer reactivated." : "Customer suspended.").then(() => setConfirming(false))}>{accessLabel}</Button></>}>
      {suspended ? <p>Approved people can regain access with their saved roles and enabled modules. Suspended and revoked users stay blocked. Saved sync and webhook settings apply again.</p>
        : <SuspensionEffects />}
    </Modal> : null}
  </div>
}
