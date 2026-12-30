import { useEffect, useEffectEvent, useRef, useState } from "react"
import type { InventorySort } from "@/components/inventory/InventoryTable"
import { useServerPages, type ServerPage } from "@/components/inventory/useServerPages"
import type { LicenseSubscriptionSummaryItem as Item } from "@/types/customers"
import type { OwnershipItem } from "./catalog"
import { lookupSubscriptions, type SubscriptionSender } from "./subscription-lookup"

/** `returnWindow` comes with the filter "Return window open" and says whether the last sync was recent enough to read it. */
type Page = ServerPage<Item> & { current: number; returnWindow?: { syncNeeded: boolean; syncedAt?: string | null } }
type Ownership = { items: OwnershipItem[]; total: number; hasAzurePlan: boolean }
const defaultSort = { key: "default", descending: false }
/** An answer about old data lists nothing as open, so rows read before it must not stay. */
const staleWindows = (page: Page) => page.returnWindow?.syncNeeded === true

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
  const server = useServerPages<Item, Page>(base + "/page", query.toString(), send, { enabled: !!base && list, invalidates: staleWindows })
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
    const response = await send(base + "/ownership", { cache: "no-store", signal })
    if (!response.ok) throw new Error()
    const result = await response.json()
    if (!Array.isArray(result?.items)) throw new Error()
    return result
  })
  const lookup = useRead(base && draftIds.length ? scope + JSON.stringify(draftIds) : null,
    signal => lookupSubscriptions(base!, draftIds, send, signal))
  return {
    server: { ...server, nextCursor: server.page?.nextCursor ?? null },
    order: { sort, change: (next?: InventorySort) => setSort(next ?? defaultSort) },
    current, ownership, lookup,
  }
}
