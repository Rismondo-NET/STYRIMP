import type { ReactNode } from "react"
import { formatDateTime } from "@/lib/datetime"
import { navIcons } from "@/components/nav-icons"
import AlertProvider, { type OverviewSoftware } from "@/components/AlertProvider"
import AttentionPanel from "@/components/AttentionPanel"
import type { AttentionSnapshot } from "@/lib/overview-attention"
import AccountMenu from "@/components/AccountMenu"
import RememberCustomer from "@/components/RememberCustomer"
import ReturnToOverview from "@/components/ReturnToOverview"
import Brand from "@/components/Brand"
import ConsoleCustomerSwitcher from "@/components/ConsoleCustomerSwitcher"
import CommandPalette from "@/components/CommandPalette"
import SidebarFrame from "@/components/SidebarFrame"
import ClientSecretExpiryWarning from "@/components/client-secrets/ClientSecretExpiryWarning"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { buildCommands, buildConsoleLinks, buildLinks, buildNavigation, deviceCapabilitiesPath, type NavItem, type NavKey } from "@/lib/navigation"
import type { SwitcherCustomer } from "@/lib/customer-switcher"
import { cn } from "@/lib/utils"
import type { ClientSecretsResponse } from "@/types/client-secrets"

type PortalShellProps = {
  variant: "customer" | "admin"
  active: NavKey
  me: {
    accountMethod?: string
    organisationAccount?: boolean
    userId?: string
    staffAppConfirmBy?: string | null
    displayName?: string | null
    customerId?: string | null
    roles: string[]
    customer?: { name?: string | null; licensesCommerceMode?: string | null } | null
  }
  licensesEnabled?: boolean
  azureEnabled?: boolean
  billingEnabled?: boolean
  pricesEnabled?: boolean
  changesEnabled?: boolean
  autopilotEnabled?: boolean
  /** Partner pages: the customer that is being worked on, and the ones to switch to. */
  customerId?: string | null
  unavailableId?: string
  hasCustomers?: boolean
  customers?: readonly (SwitcherCustomer & { licensesCommerceMode?: string | null })[]
  /** The page can show every customer at once. */
  allCustomers?: boolean
  /** Reuse Overview results, including errors and incomplete inventory. */
  attention?: AttentionSnapshot
  software?: OverviewSoftware
  /** Pages with their own header leave these out. */
  title?: string
  subtitle?: string
  preview?: boolean
  previewClientSecrets?: ClientSecretsResponse
  children: ReactNode
}

const roleLabels: Record<string, string> = {
  "Partner.Admin": "Partner admin",
  "Partner.DeviceOperator": "Partner device operator",
  "Customer.Admin": "Customer admin",
  "Customer.DeviceOperator": "Device operator",
  "Customer.LicenseManager": "License manager",
  "Customer.BillingReader": "Billing reader",
  "Customer.Viewer": "Viewer",
}

export default function PortalShell({ variant, active, me, licensesEnabled = false, azureEnabled, billingEnabled, pricesEnabled, changesEnabled, autopilotEnabled, customerId, unavailableId, customers, hasCustomers = Boolean(customers?.length), allCustomers, attention, software, title, subtitle, preview = false, previewClientSecrets, children }: PortalShellProps) {
  const isAdmin = variant === "admin"
  const canManageSecrets = isAdmin && hasPartnerAdminRole(me.roles)
  const commerceMode = (isAdmin ? customers?.find((customer) => customer.id === customerId) : me.customer)?.licensesCommerceMode
  const input = { variant, roles: me.roles, licensesEnabled, azureEnabled, billingEnabled, pricesEnabled, changesEnabled, autopilotEnabled, commerceMode, customerId, unavailableId, preview }
  const links = buildConsoleLinks(input)
  const scopeId = isAdmin ? customerId : me.customerId
  const scopeName = isAdmin ? customers?.find(item => item.id === scopeId)?.name : me.customer?.name
  const role = Object.keys(roleLabels).find((item) => me.roles.includes(item))

  function renderItem(item: NavItem) {
    const Icon = navIcons[item.key]
    if (!item.href) return <span key={item.key} className="portal-nav-link portal-nav-link-disabled" aria-disabled="true"><Icon aria-hidden="true" /><span>{item.label}</span><small>Soon</small></span>
    return <a key={item.key} className={cn("portal-nav-link", item.key === active && "portal-nav-link-active")} href={item.href} aria-current={item.key === active ? "page" : undefined} aria-label={item.short ? item.label : undefined}><Icon aria-hidden="true" /><span>{item.short ?? item.label}{item.short ? <span className="portal-nav-rest">{item.label.slice(item.short.length)}</span> : null}</span></a>
  }

  return <div className={cn("portal-shell", !isAdmin && "portal-shell-customer")}>
    {isAdmin && !preview && me.userId && customerId && scopeName ? <RememberCustomer userId={me.userId} customerId={customerId} /> : null}
    <a href="#portal-content" className="console-skip-link">Skip to content</a>
    <SidebarFrame brand={<a href={links.overview} aria-label="STYRIMP, Overview"><Brand /></a>}
      footer={<p className="portal-version">{process.env.STYRIMP_VERSION ? <span>Version {process.env.STYRIMP_VERSION}</span> : null}<a href="/legal">License and source</a></p>}>
      <nav className="portal-nav" aria-label={isAdmin ? "Partner navigation" : "Customer navigation"}>
        {buildNavigation(input).map((group) => <div key={group.label ?? "top"} className="portal-nav-group" role="group" aria-label={group.label ?? undefined}>
          {group.label ? <span className="portal-nav-heading" aria-hidden="true">{group.label}</span> : null}
          {group.items.map(renderItem)}
        </div>)}
      </nav>
    </SidebarFrame>
    <AlertProvider software={software} key={me.userId} userId={me.userId} preview={preview}>
    <div className="portal-main">
      <header className="portal-topbar">
        <CommandPalette commands={buildCommands(input, preview ? customers : [])} searchCustomers={isAdmin && !preview && hasCustomers} preview={preview} deviceCapabilitiesPath={deviceCapabilitiesPath({ variant, customerId: isAdmin ? customerId : me.customerId })} />
        <div className="portal-context">{!isAdmin ? me.customer?.name || "Customer portal"
          : active === "settings" ? "MSP settings · All customers"
          : hasCustomers || active === "billing" ? <ConsoleCustomerSwitcher hasCustomers={hasCustomers} preview={preview} billing={active === "billing"} customers={customers ?? []} customerId={scopeName ? customerId! : null} allCustomers={allCustomers} unavailable={Boolean(unavailableId)} />
          : unavailableId ? "Customer unavailable" : "Partner console"}</div>
        <div className="topbar-actions">
          <AttentionPanel previewSecrets={previewClientSecrets} key={variant + scopeId} scope={{ variant, roles: me.roles, customerId: scopeId, preview }} name={scopeName}
            unavailable={isAdmin && !scopeId && (Boolean(unavailableId) || (!allCustomers && ["overview", "devices", "licenses", "azure", "orders", "billing"].includes(active))) && !preview} overview={attention} />
          <AccountMenu method={me.accountMethod} organisation={me.organisationAccount} name={me.displayName || "Signed-in user"} role={role ? roleLabels[role] : "No role"} preview={preview} />
        </div>
      </header>
      <main id="portal-content" className="portal-content" tabIndex={-1}>
        {isAdmin && me.staffAppConfirmBy && <div className="notice-banner notice-banner-warning" role="status">
          <p className="notice-message">The new staff app needs confirmation. A partner administrator must sign in by {formatDateTime(me.staffAppConfirmBy)} or STYRIMP will return to the previous app and sign staff out.</p>
        </div>}
        {canManageSecrets ? <ClientSecretExpiryWarning preview={preview} initialStatus={preview ? previewClientSecrets : undefined} /> : null}
        {canManageSecrets && active !== "overview" ? <ReturnToOverview href={buildLinks({ ...input, customerId: "all" }).overview} /> : null}
        {title ? <div className="portal-page-title"><div><h1>{title}</h1>{subtitle ? <p>{subtitle}</p> : null}</div></div> : null}
        {children}
      </main>
    </div>
    </AlertProvider>
  </div>
}
