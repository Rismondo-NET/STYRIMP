"use client"

import { Clock } from "lucide-react"
import { useState, useSyncExternalStore } from "react"
import { Button } from "@/components/ui/button"
import type { OptionalStep } from "@/lib/partner-overview"
import styles from "./FinishSetup.module.css"

// Only this panel writes the value, and hiding it renders again.
const unchanged = () => () => {}
const read = (key: string) => { try { return window.localStorage.getItem(key) ?? "" } catch { return "" } }

/** Optional steps after setup. Hiding them is remembered in this browser for the steps listed then, so only another step brings the panel back. */
export default function NextSteps({ steps, userId }: { steps: readonly OptionalStep[]; userId: string }) {
  const key = `styrimp:next-steps:${userId}`
  const signature = steps.map(step => step.id).join()
  const [left, setLeft] = useState("")
  const saved = useSyncExternalStore(unchanged, () => read(key), () => "")
  const hidden = left === signature || steps.every(step => saved.split(",").includes(step.id))
  if (hidden || !steps.length) return null
  function hide() {
    try { window.localStorage.setItem(key, signature) } catch { /* The panel returns after a reload. */ }
    setLeft(signature)
    // The button leaves the page, so the focus moves to the page title.
    const title = document.querySelector<HTMLElement>("h1")
    if (title) { title.tabIndex = -1; title.focus() }
  }
  return <section className="overview-panel" aria-labelledby="next-steps-title">
    <div className="overview-panel-title"><h2 id="next-steps-title">Next steps</h2>
      <Button type="button" variant="ghost" size="sm" onClick={hide}>Hide next steps</Button></div>
    <ul className="overview-rows">{steps.map(step => <li key={step.id} className={styles.step}>
      <div>{step.label}<div className="overview-note">{step.note}</div></div>
      <div className={styles.action}>
        {step.state === "waiting" && <span className={styles.waiting}><Clock size={16} aria-hidden="true" />Waiting for {step.who}</span>}
        <a className="summary-link" href={step.href}>{step.action}</a>
        {step.also && <a className="summary-link" href={step.also.href}>{step.also.label}</a>}
      </div>
    </li>)}</ul>
  </section>
}
