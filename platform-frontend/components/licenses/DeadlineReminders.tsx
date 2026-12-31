import { useEffect, useState } from "react"
import { Button } from "@/components/ui/button"
import { formatDate, formatDateTime } from "@/lib/datetime"
import { notificationPath } from "@/lib/notifications"
import type { LicenseSubscriptionSummaryItem } from "@/types/customers"

type Deadline = {
  noticeId: string
  returnWindow: boolean
  occurrence: string
  dismissedAt: string | null
  canRestore: boolean
}

export function DeadlineReminders({ customerId, item, preview }: {
  customerId?: string | null
  item: LicenseSubscriptionSummaryItem
  preview?: boolean
}) {
  const path = notificationPath + "/license-reminders/" + encodeURIComponent(customerId ?? "") + "/" + encodeURIComponent(item.id)
  const [rows, setRows] = useState<Deadline[] | null>(() => preview ? [
    ...(item.termEnd ? [{ noticeId: "term", occurrence: item.termEnd, returnWindow: false, dismissedAt: null, canRestore: false }] : []),
    ...(item.cancellationAllowedUntilDate ? [{ noticeId: "window", occurrence: item.cancellationAllowedUntilDate, returnWindow: true, dismissedAt: null, canRestore: false }] : []),
  ] : null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [result, setResult] = useState("")

  useEffect(() => {
    if (preview) return
    const controller = new AbortController()
    async function read() {
      try {
        const response = await fetch(path, { cache: "no-store", signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]) })
        if (!response.ok) throw new Error()
        const data = await response.json()
        if (!Array.isArray(data)) throw new Error()
        if (!controller.signal.aborted) setRows(data)
      } catch {
        if (!controller.signal.aborted) setError("Could not check staff reminders. Reopen this subscription to try again.")
      }
    }
    void read()
    return () => controller.abort()
  }, [path, preview])

  async function change(row: Deadline) {
    if (busy || !rows) return
    setBusy(true)
    setError("")
    setResult("")
    const dismiss = !row.dismissedAt
    try {
      if (preview) {
        if (new URLSearchParams(location.search).get("state") === "reminder-refused") {
          setError("This reminder has changed. Reopen the subscription to check it.")
          return
        }
        setRows(rows.map(value => value === row ? { ...value, dismissedAt: dismiss ? new Date().toISOString() : null, canRestore: dismiss } : value))
      } else {
        const response = await fetch(path, {
          method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ noticeId: row.noticeId, dismiss }), signal: AbortSignal.timeout(10000),
        })
        const data = await response.json()
        if (!response.ok && data?.message) { setError(data.message); return }
        if (!response.ok || !Array.isArray(data)) throw new Error()
        setRows(data)
      }
      setResult(dismiss ? "Deadline dismissed for all staff." : "Deadline restored for all staff.")
    } catch {
      setError("Could not confirm the change. Reopen this subscription to check staff reminders.")
    } finally { setBusy(false) }
  }

  if (!rows) return error ? <p role="alert">{error}</p> : <p role="status">Checking staff reminders…</p>
  if (!rows.length) return <p>No staff reminders recorded for these dates.</p>
  return <>
    <p>Dismiss a deadline to stop further emails for all staff for that date. You can restore it within 30 days.</p>
    {rows.map(row => {
      const label = row.returnWindow ? "Return window " + formatDateTime(row.occurrence) + " Vienna" : "Term end " + formatDate(row.occurrence)
      return <div key={row.noticeId}>
        <span>{label}</span>
        {row.dismissedAt && !row.canRestore ? "Dismissed · Restore period ended" :
          <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => void change(row)}>
            {row.dismissedAt ? "Restore deadline" : "Dismiss deadline"}<span className="sr-only"> for {label}</span>
          </Button>}
      </div>
    })}
    {error && <p role="alert">{error}</p>}
    <p role="status">{result}</p>
  </>
}
