import { useEffect, useRef, useState } from "react"
import { noteTerm, seatPath, SeatReader, type SeatAnswer, type SeatReport } from "@/lib/reducible-seats"
import { serverNow } from "@/lib/server-clock"

export async function readSeats(path: string, id: string, signal: AbortSignal): Promise<SeatAnswer> {
  const started = serverNow()
  const answer = await askSeats(path, id, signal)
  // A throttled or abandoned question says nothing about the subscription. The server dates its own failures. Without
  // that, a failure is as old as the question.
  if (!answer.throttled && !signal.aborted) noteTerm(path, answer.report, answer.attemptedAt ?? new Date(started).toISOString())
  return answer
}

async function askSeats(path: string, id: string, signal: AbortSignal): Promise<SeatAnswer> {
  try {
    const response = await fetch(path, { signal, cache: "no-store" })
    if (!response.ok) {
      const failure = await response.json().catch(() => null)
      const attemptedAt = Number.isFinite(Date.parse(failure?.attemptedAt)) ? failure.attemptedAt as string : undefined
      if (response.status === 409) return { attemptedAt, report: { reported: false, total: null, windows: [], renewalInProgress: true } }
      return { attemptedAt, report: null, throttled: response.status === 429, retryAfter: response.headers.get("retry-after") }
    }
    const data = await response.json()
    const valid = data?.subscriptionId === id && Array.isArray(data.windows) && Number.isFinite(Date.parse(data.readAt))
    return { serverDate: response.headers.get("date"), report: valid ? data : null }
  } catch {
    return { report: null }
  }
}

// The cart and review share a single lookup, even while the target quantity is edited.
// A sync gives the subscription a new time and with it a new lookup.
export function useReducibleSeats(base: string | null, items: { id: string; lastSeenAt?: string | null }[], edit?: string) {
  const [reports, setReports] = useState<Record<string, SeatReport | null>>({})
  const reader = useRef<SeatReader | null>(null)
  const keyOf = (item: { id: string; lastSeenAt?: string | null }) => `${seatPath(base ?? "", item.id)}#${item.lastSeenAt ?? ""}`
  const selection = JSON.stringify(items.map(item => [item.id, keyOf(item)]))

  useEffect(() => {
    if (!base) return
    const current = new SeatReader((id, signal) => readSeats(seatPath(base, id), id, signal),
      (key, report) => setReports(previous => ({ ...previous, [key]: report })))
    reader.current = current
    const resume = () => current.setVisible(!document.hidden)
    resume()
    document.addEventListener("visibilitychange", resume)
    window.addEventListener("focus", resume)
    return () => {
      document.removeEventListener("visibilitychange", resume)
      window.removeEventListener("focus", resume)
      current.close()
      reader.current = null
    }
  }, [base])

  useEffect(() => {
    reader.current?.want(JSON.parse(selection))
  }, [base, selection, edit])

  return (item: { id: string; lastSeenAt?: string | null }) => base ? reports[keyOf(item)] : null
}
