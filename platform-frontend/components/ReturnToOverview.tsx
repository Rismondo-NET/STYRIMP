"use client"

import { ArrowLeft } from "lucide-react"
import { useSyncExternalStore } from "react"
import styles from "./ReturnToOverview.module.css"

const never = () => () => {}
const marked = () => new URLSearchParams(window.location.search).get("from") === "overview"

/** The setup and next-step lists open the page of each step with this mark. Without it nothing is shown. */
export default function ReturnToOverview({ href }: { href: string }) {
  const from = useSyncExternalStore(never, marked, () => false)
  if (!from) return null
  return <nav className={styles.back} aria-label="Return"><a className="summary-link" href={href}><ArrowLeft size={16} aria-hidden="true" />Back to Overview</a></nav>
}
