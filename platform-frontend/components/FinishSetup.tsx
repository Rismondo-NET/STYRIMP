import { CircleCheck, Clock } from "lucide-react"
import BackupNow from "@/components/BackupNow"
import { buildLinks, type NavigationInput } from "@/lib/navigation"
import { needsSetup, setupSteps, type Setup } from "@/lib/partner-overview"
import type { SwitcherCustomer } from "@/lib/customer-switcher"
import styles from "./FinishSetup.module.css"

export default function FinishSetup({ setup, scope, customers, hasCustomers = customers.length > 0, activeCount }: {
  /** The number of active customers the server counted. The list can hold fewer, or none. */
  setup: Setup | null; scope: NavigationInput; hasCustomers?: boolean; activeCount?: number; customers: readonly Pick<SwitcherCustomer, "id" | "name" | "status">[]
}) {
  if (scope.variant !== "admin" || !scope.roles.includes("Partner.Admin")) return null
  const links = buildLinks(scope)
  if (!setup) return <p role="alert" className="notice-banner notice-banner-error">Could not check setup. <a className="summary-link" href={links.overview}>Reload Overview</a></p>
  if (!needsSetup(setup)) return null
  const active = customers.filter(c => c.status === "active")
  const target = active.find(c => c.id === scope.customerId) ?? (active.length === 1 ? active[0] : undefined)
  const steps = setupSteps(setup, {
    links, accessRequests: buildLinks({ ...scope, customerId: null }).accessRequests,
    target, customerLink: id => buildLinks({ ...scope, customerId: id }).customer, hasCustomers, hasActive: (activeCount ?? active.length) > 0,
  })
  // The one filled button belongs to the first required step that is ready for you.
  const next = steps.find(s => s.required && s.state === "next" && !s.blocked)
  const finished = steps.filter(s => s.state === "done").length
  return <section className="overview-panel" aria-labelledby="setup-title">
    <div className="overview-panel-title"><h2 id="setup-title">Finish setup</h2>
      <span className={styles.count}>{finished} of {steps.length} done</span></div>
    <ol className="overview-rows">{steps.map(step => <li key={step.id} className={styles.step}>
      <div>{step.label}{step.state !== "done" && step.note && <div className="overview-note">{step.note}</div>}
        {step.state !== "done" && !step.blocked && target && step.id === "sync" && <div className="overview-note">{target.name}</div>}</div>
      {step.state === "done" ? <span className={styles.done}><CircleCheck size={16} aria-hidden="true" />Done</span>
        : <div className={styles.action}>
          {step.state === "waiting" && <span className={styles.waiting}><Clock size={16} aria-hidden="true" />Waiting for {step.who}</span>}
          {step.state === "unknown" && <span>Could not check</span>}
          {step.blocked && <span>{step.blocked}</span>}
          {step.blocked ? step.also && <a className="summary-link" href={step.also.href}>{step.also.label}</a> : <>
            {step.backup && step.state === "next" && <BackupNow primary={step === next} preview={scope.preview} />}
            <a className={step === next && !step.backup ? "ui-button ui-button-default ui-button-size-default" : "summary-link"} href={step.href}
              aria-label={`${step.action}: ${step.label}`}>{step.action}</a>
            {step.also && <a className="summary-link" href={step.also.href}>{step.also.label}</a>}</>}</div>}
    </li>)}</ol>
  </section>
}
