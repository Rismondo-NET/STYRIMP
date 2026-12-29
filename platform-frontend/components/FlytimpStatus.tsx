import { useEffect, useState } from "react"
import { formatDateTime } from "@/lib/datetime"

export const connectionLabels = { not_configured: "Not set up", ready: "Connected", needs_attention: "Needs attention", unavailable: "Unavailable" }

type Status = {
  state?: keyof typeof connectionLabels
  summaryAt?: string | null
  portalVisible?: boolean
  showToCustomer?: boolean
}

export function portalVisibility(data: Status, active: boolean) {
  if (!data.showToCustomer) return "Hidden"
  if (!active) return "Hidden while suspended"
  if (data.portalVisible === false) return "Access paused"
  return data.portalVisible ? "Visible" : "Unknown"
}

export function useReportClock() {
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 60_000)
    return () => clearInterval(timer)
  }, [])
  return now
}

export function reportAge(at: string | null | undefined, now: number) {
  if (!at) return "No saved report"
  const minutes = Math.floor((now - Date.parse(at)) / 60_000)
  if (!Number.isFinite(minutes)) return "Age unknown"
  if (minutes < 1) return "Just now"
  const [count, unit] = minutes < 60 ? [minutes, "minute"]
    : minutes < 1440 ? [Math.floor(minutes / 60), "hour"] : [Math.floor(minutes / 1440), "day"]
  return `${count} ${unit}${count === 1 ? "" : "s"} ago`
}

export function FlytimpStatus({ data, active }: { data: Status; active: boolean }) {
  const now = useReportClock()
  return <div>
    <p>Connection · <strong>{data.state ? connectionLabels[data.state] : "Unknown"}</strong></p>
    <p>Saved report · {reportAge(data.summaryAt, now)}{data.summaryAt && ` (${formatDateTime(data.summaryAt)} Vienna time)`}</p>
    <p>Customer portal · {portalVisibility(data, active)}</p>
  </div>
}
