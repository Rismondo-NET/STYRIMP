import { useEffect, useState } from "react"
import { readPreview, type ChangeRequest, type ImpactDetail } from "@/lib/change-requests"
import type { ChangeSender } from "./useChangePages"
import styles from "./ChangeRequests.module.css"

export default function ImpactPreview({ row, impact, send }: { row: ChangeRequest; impact: string; send: ChangeSender }) {
  const [detail, setDetail] = useState<ImpactDetail | null>()
  useEffect(() => {
    const controller = new AbortController()
    // A refused detail read must leave the list, open drawer and manual checklist alone.
    void readPreview(row, send, controller.signal).then(result => {
      if (!controller.signal.aborted) setDetail(result)
    })
    return () => controller.abort()
  }, [row, send])

  return <section className={styles.preview} aria-label="Impact">
    <span>{impact}</span>
    {detail === undefined && (row.kind === "assign_license" || row.kind === "disable_user") &&
      <span className={styles.muted} role="status">Reading saved details...</span>}
    {detail && (detail.warning
      ? <span role="alert" className="notice-banner notice-banner-warning">{detail.message}</span>
      : <span role="status">{detail.message}</span>)}
  </section>
}
