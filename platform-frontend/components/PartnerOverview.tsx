import { Building2, Monitor, Plus, ShoppingCart } from "lucide-react"
import { OverviewAttention } from "@/components/AttentionList"
import styles from "./FinishSetup.module.css"
import FinishSetup from "@/components/FinishSetup"
import PortalShell from "@/components/PortalShell"
import { buildLinks } from "@/lib/navigation"
import { overviewDate } from "@/lib/overview-attention"
import { needsSetup, partnerSummary, type Setup, type StoredOverview } from "@/lib/partner-overview"
import type { CustomerListItem } from "@/types/customers"
import type { MeResponse } from "@/types/modules"

export default function PartnerOverview({ me, customers, setup, data, accessPaused, preview }: {
  me: MeResponse; customers: CustomerListItem[]; setup: Setup | null; data: StoredOverview | null; accessPaused: boolean | null; preview?: boolean
}) {
  const scope = { variant: "admin" as const, roles: me.roles, preview }
  const links = buildLinks(scope)
  const { active, registered, outdated, orders, snapshot } = partnerSummary(customers, data, scope, accessPaused)
  const starting = setup && needsSetup(setup)
  const showAlerts = snapshot.items.length > 0 || (setup && !starting && customers.length > 0)
  const figures = [
    { label: "Customers", value: active, detail: "Active tenants", Icon: Building2, href: links.customers },
    { label: "Devices", value: registered ?? "Unavailable", detail: registered !== null && outdated ? `${outdated} customer${outdated === 1 ? "" : "s"} out of date` : "Registered at last sync", Icon: Monitor, href: links.customers },
    { label: "Orders", value: orders ?? "Unavailable", detail: "To approve or order", Icon: ShoppingCart, href: buildLinks({ ...scope, customerId: "all" }).orders },
  ]
  return <PortalShell variant="admin" active="overview" allCustomers me={me} customers={customers} preview={preview} attention={snapshot}>
    <div className="overview">
      <div className="portal-page-title">
        <div><h1>Overview</h1><p>{starting ? "Set up your workspace" : "All customers"}
          {snapshot.readAt && <> · Read {overviewDate(snapshot.readAt)} Vienna time</>}</p></div>
        {!starting && <a className="ui-button ui-button-default ui-button-size-default" href={links.customers}><Plus aria-hidden="true" />Add customer</a>}
      </div>
      <FinishSetup scope={scope} setup={setup} customers={customers} />
      {showAlerts && <OverviewAttention items={snapshot.items} named />}
      {!starting && !customers.length && <p className="empty-panel">No customers yet. Open Customers to add your first tenant.</p>}
      {(!starting || setup?.synced) && customers.length > 0 && <ul className={`overview-standing ${styles.figures}`} aria-label="Services at a glance">
        {figures.map(({ label, value, detail, Icon, href }) => <li key={label}>
          <Icon className="state-icon" aria-hidden="true" /><span>{label}</span>
          <a href={href} aria-label={`${label}: ${value}`}>{value}</a><span>{detail}</span>
        </li>)}
      </ul>}
    </div>
  </PortalShell>
}
