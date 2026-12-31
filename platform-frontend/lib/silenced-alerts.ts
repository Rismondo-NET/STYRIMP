import { createContext, useContext, useEffect } from "react"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"

/** Alert id and when it returns. Null keeps it silent until its condition, and with it the id, changes. */
export type Silenced = Record<string, number | null>
type Preference = { alertId: string; until: string | null }
type Change = { id: string; until?: number | null }
const path = "/api/v1/attention/silenced"
const day = 24 * 60 * 60 * 1000
export const silenceChoices = [
  { label: "Until it changes", days: null }, { label: "For 1 day", days: 1 }, { label: "For 7 days", days: 7 },
] as const

const valid = (id: string) => /^[a-z0-9][a-z0-9:.,_+ -]*$/i.test(id)

// A long list of suspended subscription IDs can exceed the server's key limit.
// Keep ordinary IDs unchanged so existing browser preferences still match.
export function preferenceId(id: string) {
  if (id.length <= 512 && valid(id)) return id
  let hash = BigInt("14695981039346656037")
  for (let i = 0; i < id.length; i++) hash = BigInt.asUintN(64, (hash ^ BigInt(id.charCodeAt(i))) * BigInt(1099511628211))
  return `condition:${hash.toString(16)}`
}

/** Damaged or foreign content never hides an alert. */
export function readSilenced(text: string | null, now = Date.now()): Silenced {
  try {
    const data = JSON.parse(text ?? "{}")
    if (!data || typeof data !== "object" || Array.isArray(data)) return {}
    const active = Object.entries(data).filter((entry): entry is [string, number | null] => {
      const [id, until] = entry
      return valid(id) && (until === null || (typeof until === "number" && until > now && until <= now + 7 * day))
    })
    return Object.fromEntries(active.slice(-200).map(([id, until]) => [preferenceId(id), until]))
  } catch {
    return {}
  }
}

export function splitSilenced<T extends { id: string; transient?: boolean }>(items: readonly T[], silenced: Silenced) {
  const hidden = (item: T) => !item.transient && Object.hasOwn(silenced, preferenceId(item.id))
  // Count, silence and restore a condition once, even when two sources report it.
  const conditions = new Map<string, T>()
  for (const item of items) {
    if (!conditions.has(item.id) || item.transient) conditions.set(item.id, item)
  }
  const unique = [...conditions.values()]
  return { shown: unique.filter(item => !hidden(item)), hidden: unique.filter(hidden) }
}

function preference(id: string, until: number | null): Preference {
  return { alertId: id, until: until === null ? null : new Date(until).toISOString() }
}

async function request(method: "GET" | "PUT" | "DELETE", body?: unknown, signal?: AbortSignal): Promise<Silenced> {
  const timeout = AbortSignal.timeout(10000)
  const response = await fetch(path, {
    method, cache: "no-store", signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
    ...(body !== undefined && { headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }),
  })
  if (!response.ok) throw new Error("Could not confirm your alert preferences.")
  const data: Preference[] = await response.json()
  return Object.fromEntries(data.map(({ alertId, until }) => [alertId, until === null ? null : Date.parse(until)]))
}

export async function loadSilenced(userId: string, signal?: AbortSignal): Promise<Silenced> {
  const key = `styrimp-silenced-${userId}`
  let previous: string | null = null
  try { previous = localStorage.getItem(key) } catch { /* Browser storage is optional. */ }
  const changes = Object.entries(readSilenced(previous)).map(([id, until]) => preference(id, until))
  const result = changes.length ? await request("PUT", changes, signal) : await request("GET", undefined, signal)
  if (previous !== null) {
    try { if (localStorage.getItem(key) === previous) localStorage.removeItem(key) } catch { /* Import is idempotent. */ }
  }
  return result
}

export function applyChange(current: Silenced, { id, until }: Change): Silenced {
  const next = { ...current }
  if (until === undefined) delete next[id]
  else next[id] = until
  return next
}

const empty: Silenced = {}

export function useAlertPreferences(userId: string | undefined, preview: boolean) {
  const client = useQueryClient()
  const key = ["silenced-alerts", userId] as const
  const query = useQuery({
    queryKey: key, queryFn: ({ signal }) => loadSilenced(userId!, signal), enabled: !!userId && !preview,
    refetchOnWindowFocus: "always", retry: false, networkMode: "always",
  })
  const current = query.isError ? empty : query.data ?? empty
  const write = useMutation({
    networkMode: "always",
    mutationFn: async (change: Change) => {
      if (preview) return applyChange(current, change)
      return change.until === undefined ? request("DELETE", { alertId: change.id })
        : request("PUT", preference(change.id, change.until))
    },
    onMutate: () => client.cancelQueries({ queryKey: key }),
    onSuccess: data => { client.setQueryData(key, data) },
  })

  useEffect(() => {
    if (preview || !userId || write.isPending) return
    const refresh = () => { void client.refetchQueries({ queryKey: ["silenced-alerts", userId] }, { cancelRefetch: false }) }
    window.addEventListener("focus", refresh)
    return () => window.removeEventListener("focus", refresh)
  }, [client, preview, userId, write.isPending])

  useEffect(() => {
    const ends = Object.values(current).filter(value => value !== null)
    if (!ends.length) return
    const timer = setTimeout(() => {
      client.setQueryData<Silenced>(["silenced-alerts", userId], value =>
        Object.fromEntries(Object.entries(value ?? {}).filter(([, until]) => until === null || until > Date.now())))
    }, Math.max(0, Math.min(...ends) - Date.now()) + 50)
    return () => clearTimeout(timer)
  }, [client, current, userId])

  // Only the pending change overlays the last confirmed state. A failed write removes it automatically.
  const enabled = userId && !write.isPending && !query.isError
  return {
    loading: !!userId && !preview && query.isPending,
    /** A change is being written. */
    saving: write.isPending,
    error: query.isError ? "Could not load silenced alerts. Showing all alerts. Reload the page to try again."
      : write.isError ? "Could not save your alert change. Check your connection and try again." : "",
    silenced: write.isPending ? applyChange(current, write.variables) : current,
    silence: enabled ? (id: string, days: number | null) =>
      write.mutate({ id: preferenceId(id), until: days === null ? null : Date.now() + days * day }) : undefined,
    restore: enabled ? (id: string) => write.mutate({ id: preferenceId(id) }) : undefined,
  }
}

export const AlertPreferences = createContext<ReturnType<typeof useAlertPreferences> | null>(null)
export function useSilencedAlerts() {
  const state = useContext(AlertPreferences)
  if (!state) throw new Error("Missing alert preferences.")
  return state
}
