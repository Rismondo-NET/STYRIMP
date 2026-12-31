import { useEffect, useRef, useState } from "react"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { previewStatus, readPreview, type ChangePreview, type ChangeRequest } from "@/lib/change-requests"
import { formatDateTime } from "@/lib/datetime"
import type { ChangeSender } from "./useChangePages"
import styles from "./ChangeRequests.module.css"

export default function ImpactPreview({ row, read }: { row: ChangeRequest; read: ChangeSender }) {
  const [preview, setPreview] = useState<ChangePreview | "loading" | "error" | null>(null)
  const pending = useRef<AbortController | null>(null)
  useEffect(() => () => pending.current?.abort(), [])

  async function toggle() {
    pending.current?.abort()
    if (preview && preview !== "error") {
      setPreview(null)
      return
    }
    const controller = new AbortController()
    pending.current = controller
    setPreview("loading")
    const result = await readPreview(row, read, controller.signal).catch(() => null)
    if (!controller.signal.aborted) setPreview(result ?? "error")
  }

  return <section className={styles.preview} aria-label="Impact preview">
    <Button type="button" variant="outline" aria-expanded={preview !== null} onClick={toggle}>
      {preview === "error" ? "Retry preview" : preview ? "Hide preview" : "Preview impact"}
    </Button>
    {preview === "loading" ? <span role="status">Loading impact preview...</span> :
      preview === "error" ? <span role="alert">Could not load the preview. Try again or refresh the request list.</span> :
      preview && <>
        <span role="status">{preview.impact}</span>
        {preview.syncedAt && <span className={styles.muted}>Partner Center inventory · {formatDateTime(preview.syncedAt)}</span>}
        <ul>{preview.checks.map(check => <li key={check.code}>
          <Badge variant={previewStatus[check.status].variant}>{previewStatus[check.status].label}</Badge>
          <span>{check.message}</span>
        </li>)}</ul>
        <span><strong>Check by hand</strong> · {preview.manualStep}</span>
      </>}
  </section>
}
