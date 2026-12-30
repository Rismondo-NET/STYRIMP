import { CircleCheck } from "lucide-react"
import { buildLinks, type NavigationInput } from "@/lib/navigation"
import { needsSetup, optionalSteps, type Setup } from "@/lib/partner-overview"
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
  const add = links.customers + "?add=1"
  const [prices, signIn, approve] = optionalSteps(setup, { ...links, accessRequests: buildLinks({ ...scope, customerId: null }).accessRequests })
  const steps = [
    { label: "Connect Partner Center", done: setup.connected, href: add, action: "Find customers", note: "Read the customer list from Partner Center." },
    { label: "Add your first customer", done: setup.customer, href: add, action: "Add customer" },
    { label: "Sync permitted services", done: setup.synced, href: sync, action: target ? "Open sync" : "Choose customer", note: target?.name, blocked: !hasCustomers && setup.customer === false ? "Add a customer first." : undefined },
    ...(setup.missingExpiry ? [{ label: "Record the expiry date", done: false, href: links.clientSecrets, action: "Open app registrations", note: "Add missing dates to get reminders 30 days before expiry." }] : []),
    { label: prices.label, done: prices.done, href: prices.href, action: prices.action, note: prices.note, also: prices.also },
    { label: "Back up the workspace", done: setup.backup, href: links.backups, action: "Open backups", note: "Run one backup and let it finish verification." },
    { label: signIn.label, done: signIn.done, href: signIn.href, action: signIn.action, note: signIn.note },
    { label: approve.label, done: approve.done, href: approve.href, action: approve.action, note: approve.note, also: approve.also, blocked: approve.blocked },
  ]
  const next = steps.find(s => s.done === false && !s.blocked && [add, sync, links.backups].includes(s.href))
  return <section className="overview-panel" aria-labelledby="setup-title">
    <div className="overview-panel-title"><h2 id="setup-title">Finish setup</h2></div>
    <ol className="overview-rows">{steps.map(step => <li key={step.label} className={styles.step}>
      <div>{step.label}{!step.done && step.note && <div className="overview-note">{step.note}</div>}</div>
      {step.done ? <span className={styles.done}><CircleCheck size={16} aria-hidden="true" />Done</span>
        : <div className={styles.action}>{step.done == null && <span>Could not check</span>}
          {step.blocked || <>
            <a className={step === next ? "ui-button ui-button-default ui-button-size-default" : "summary-link"} href={step.href}>{step.action}</a>
            {"also" in step && step.also && <a className="summary-link" href={step.also.href}>{step.also.label}</a>}</>}</div>}
    </li>)}</ol>
  </section>
}
