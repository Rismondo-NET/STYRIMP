import { useCallback, useEffect, useEffectEvent, useRef, useState } from "react"
import type { InventorySort } from "@/components/inventory/InventoryTable"
import { useServerPages, type ServerPage } from "@/components/inventory/useServerPages"
import type { LicenseSubscriptionSummaryItem as Item } from "@/types/customers"
import type { OwnershipItem } from "./catalog"
import { lookupSubscriptions, type SubscriptionSender } from "./subscription-lookup"

/** `returnWindow` comes with the filter "Return window open": the sync the rows belong to, whether it was recent enough, and the server time. */
type Page = ServerPage<Item> & { current: number; syncedAt?: string | null; returnWindow?: { syncNeeded: boolean; syncedAt?: string | null; readAt?: string | null } }
type Ownership = { items: OwnershipItem[]; total: number; hasAzurePlan: boolean }
const defaultSort = { key: "default", descending: false }
/** Rows of two syncs must not be listed together. Only the window filter has this field. */
const generation = (page: Page) => page.returnWindow?.syncedAt ?? ""
const newest = (page: Page) => ({ returnWindow: page.returnWindow, syncedAt: page.syncedAt })

function useRead<T>(key: string | null, read: (signal: AbortSignal) => Promise<T>) {
  const [attempt, setAttempt] = useState(0)
  const [result, setResult] = useState<{ key: string; attempt: number; data: T | null }>()
  const load = useEffectEvent(read)
  useEffect(() => {
    if (!key) return
    const controller = new AbortController()
    void load(controller.signal).catch(() => null).then(data => {
      if (!controller.signal.aborted) setResult({ key, attempt, data })
    })
    return () => controller.abort()
  }, [key, attempt])
  return { data: result?.key === key && result.attempt === attempt ? result.data : undefined, retry: () => setAttempt(n => n + 1) }
}

export function useSubscriptionPages(base: string | null, list: boolean, view: { search: string; status: string; renewal: string },
  draftIds: string[], synced?: string | null, send: SubscriptionSender = fetch) {
  const [sort, setSort] = useState(defaultSort)
  const query = new URLSearchParams({ ...view, sort: sort.key, direction: sort.descending ? "desc" : "asc" })
  // Every answer brings the server's clock, so deadlines do not depend on the browser's. The header has whole seconds: count the
  // second as over, so a deadline ends early rather than late.
  const [serverTime, setServerTime] = useState<string>()
  const read = useCallback<SubscriptionSender>(async (...request) => {
    const response = await send(...request)
    const date = Date.parse(response.headers.get("date") ?? "")
    if (Number.isFinite(date)) setServerTime(new Date(date + 999).toISOString())
    return response
  }, [send])
  const server = useServerPages<Item, Page>(base + "/page", query.toString(), read, { enabled: !!base && list, generation, newest })
  // The number in the page header does not depend on the filters. Keep it while the next page loads.
  const [current, setCurrent] = useState<number>()
  if (server.denied && current !== undefined) setCurrent(undefined)
  if (server.page && server.page.current !== current) setCurrent(server.page.current)
  const reload = useEffectEvent(() => { if (base && list) void server.refresh() })
  const previous = useRef(synced)
  useEffect(() => {
    if (previous.current !== synced) {
      previous.current = synced
      reload()
    }
  }, [synced])
  const scope = JSON.stringify([base, synced])
  const ownership = useRead<Ownership>(base && !list ? scope : null, async signal => {
    const response = await read(base + "/ownership", { cache: "no-store", signal })
    if (!response.ok) throw new Error()
    const result = await response.json()
    if (!Array.isArray(result?.items)) throw new Error()
    return result
  })
  // A live page can see a sync before the header does. Keep that time across filters.
  const [inventoryAt, setInventoryAt] = useState(0)
  const latest = Math.max(inventoryAt, Date.parse(server.page?.syncedAt ?? "") || 0)
  if (latest > inventoryAt) setInventoryAt(latest)
  const lookup = useRead(base && draftIds.length ? JSON.stringify([base, Math.max(latest, Date.parse(synced ?? "") || 0), draftIds]) : null,
    signal => lookupSubscriptions(base!, draftIds, read, signal))
  return {
    server: { ...server, nextCursor: server.page?.nextCursor ?? null },
    order: { sort, change: (next?: InventorySort) => setSort(next ?? defaultSort) },
    current, ownership, lookup, serverTime,
  }
}
