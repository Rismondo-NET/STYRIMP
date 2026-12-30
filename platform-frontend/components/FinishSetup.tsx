import { CircleCheck } from "lucide-react"
import { buildLinks, type NavigationInput } from "@/lib/navigation"
import { needsSetup, type Setup } from "@/lib/partner-overview"
import type { SwitcherCustomer } from "@/lib/customer-switcher"
import styles from "./FinishSetup.module.css"

export default function FinishSetup({ setup, scope, customers, hasCustomers = customers.length > 0 }: {
  setup: Setup | null; scope: NavigationInput; hasCustomers?: boolean; customers: readonly Pick<SwitcherCustomer, "id" | "name" | "status">[]
}) {
  if (scope.variant !== "admin" || !scope.roles.includes("Partner.Admin")) return null
  const links = buildLinks(scope)
  if (!setup) return <p role="alert" className="notice-banner notice-banner-error">Could not check setup. <a className="summary-link" href={links.overview}>Reload Overview</a></p>
  if (!needsSetup(setup)) return null
  const active = customers.filter(c => c.status === "active")
  const target = active.find(c => c.id === scope.customerId) ?? (active.length === 1 ? active[0] : undefined)
  const sync = target ? buildLinks({ ...scope, customerId: target.id }).customer + "#sync" : links.customers
  const app = setup.configured ? undefined : "Configure STYRIMP - Customer Portal first."
  const add = links.customers + "?add=1"
  const steps = [
    { label: "Connect Partner Center", done: setup.connected, href: add, action: "Find customers", note: "Read the customer list from Partner Center." },
    { label: "Add your first customer", done: setup.customer, href: add, action: "Add customer" },
    { label: "Sync permitted services", done: setup.synced, href: sync, action: target ? "Open sync" : "Choose customer", note: target?.name, blocked: !hasCustomers && setup.customer === false ? "Add a customer first." : undefined },
    ...(setup.missingExpiry ? [{ label: "Record the expiry date", done: false, href: links.clientSecrets, action: "Open app registrations", note: "Add missing dates to get reminders 30 days before expiry." }] : []),
    { label: "Check prices", done: setup.prices, href: links.priceLists, action: "Review price lists", note: "Optional. Only needed for price estimates." },
    { label: "Back up the workspace", done: setup.backup, href: links.backups, action: "Open backups", note: "Run one backup and let it finish verification." },
    { label: "Enable customer sign-in", done: setup.signIn, href: links.customerSignIn, action: setup.configured ? "Configure sign-in" : "Set up customer app", note: "Optional. Partner staff can work without customer access." },
    { label: "Approve the first request", done: setup.approved, href: buildLinks({ ...scope, customerId: null }).accessRequests, action: "Review requests", note: "Optional. Wait until someone requests access.", blocked: app ?? (setup.signIn === false ? "Enable sign-in first." : undefined) },
  ]
  const next = steps.find(s => s.done === false && !s.blocked && [add, sync, links.backups].includes(s.href))
  return <section className="overview-panel" aria-labelledby="setup-title">
    <div className="overview-panel-title"><h2 id="setup-title">Finish setup</h2></div>
    <ol className="overview-rows">{steps.map(step => <li key={step.label} className={styles.step}>
      <div>{step.label}{!step.done && step.note && <div className="overview-note">{step.note}</div>}</div>
      {step.done ? <span className={styles.done}><CircleCheck size={16} aria-hidden="true" />Done</span>
        : <div className={styles.action}>{step.done == null && <span>Could not check</span>}
          {step.blocked || <a className={step === next ? "ui-button ui-button-default ui-button-size-default" : "summary-link"} href={step.href}>{step.action}</a>}</div>}
    </li>)}</ol>
  </section>
}
