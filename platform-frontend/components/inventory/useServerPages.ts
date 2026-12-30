import { useCallback, useEffect, useRef, useState } from "react"

export type ServerPage<T> = {
  items: T[]
  total: number
  counts: Record<string, number>
  nextCursor: string | null
}
type Options = {
  enabled?: boolean
  /** Sent with the first page only, for values the server needs once. */
  first?: string
  /** Read again every minute and when the window gets the focus. Off for lists that would ask another service. */
  live?: boolean
  /**
   * Names the state that the rows of an answer belong to. When a page of the same read names another one, the rows of the two states
   * must not mix, so the read starts again from the first page.
   */
  generation?: (page: never) => string
  /** Fields that come from the newest answer, on top of the total, the counts and the cursor. All other fields stay as the first page had them. */
  newest?: (page: never) => object
}
type Sender = (input: string, init?: RequestInit) => Promise<Response>

/** Reads a list page by page. Search, filters and order are part of the query and always apply to all rows on the server. */
export function useServerPages<T extends { id: string }, P extends ServerPage<T>>(path: string, query: string, send: Sender = fetch,
  { enabled = true, first = "", live = true, generation, newest }: Options = {}) {
  const key = path + "?" + query
  const [result, setResult] = useState<{ key: string; page: P; stale?: boolean }>()
  const [failure, setFailure] = useState<{ key: string; append: boolean; message?: string }>()
  const [denied, setDenied] = useState(false)
  const [loading, setLoading] = useState(true)
  const pending = useRef<AbortController | null>(null)
  const current = useRef<P | undefined>(undefined)

  const read = useCallback(async (append: boolean) => {
    pending.current?.abort()
    const controller = new AbortController()
    pending.current = controller
    setLoading(true)
    setFailure(undefined)
    const old = current.current
    // Refresh the loaded range at once so a change never collapses a long list back to page one.
    let cursor = append ? old?.nextCursor : null
    let start = append ? old : undefined
    const rows = new Map((append && old ? old.items : []).map(row => [row.id, row]))
    let wanted = append ? 0 : old?.items.length ?? 0
    let restarted = false
    let changes = 0
    let message: string | undefined
    try {
      let data: P
      for (;;) {
        const params = new URLSearchParams(query)
        if (cursor) params.set("cursor", cursor)
        else for (const [name, value] of new URLSearchParams(first)) params.set(name, value)
        const response = await send(path + "?" + params, { signal: controller.signal, cache: "no-store" })
        if (response.status === 400 && cursor && !restarted) {
          // A page mark expires when the server restarts. Read the list again, up to the page asked for.
          restarted = true
          cursor = null
          rows.clear()
          wanted = (old?.items.length ?? 0) + (append ? 1 : 0)
          continue
        }
        if (!response.ok) {
          if (!controller.signal.aborted && (response.status === 401 || response.status === 403)) {
            current.current = undefined
            setResult(undefined)
            setDenied(true)
            append = false
          }
          message = (await response.json().catch(() => null))?.message
          throw new Error()
        }
        data = await response.json()
        if (controller.signal.aborted) return
        if (cursor && start && generation && generation(data as never) !== generation(start as never)) {
          // The list changed between two pages. Rows of both states would be wrong together, so read it again from the first page.
          if (++changes > 3) throw new Error()
          cursor = null
          start = undefined
          rows.clear()
          wanted = (old?.items.length ?? 0) + (append ? 1 : 0)
          continue
        }
        if (!cursor) start = data
        for (const row of data.items) rows.set(row.id, row)
        cursor = data.nextCursor
        if (!cursor || rows.size >= wanted) break
      }
      const page = { ...start!, total: data.total, counts: data.counts, nextCursor: data.nextCursor, ...newest?.(data as never), items: Array.from(rows.values()) }
      current.current = page
      setDenied(false)
      setResult(previous => ({ key, page, stale: append && previous?.stale }))
    } catch {
      if (!controller.signal.aborted) {
        // Retry clears the error banner immediately. Only a full read restores freshness.
        if (!append) setResult(previous => previous?.key === key ? { ...previous, stale: true } : previous)
        setFailure({ key, append, message })
      }
    } finally {
      if (!controller.signal.aborted) {
        pending.current = null
        setLoading(false)
      }
    }
  }, [path, query, key, first, send, generation, newest])

  // A change may finish after the user has already changed the search.
  const latest = useRef(read)
  useEffect(() => {
    latest.current = read
    if (!enabled) return
    current.current = undefined
    const start = setTimeout(() => void read(false), 180)
    const refresh = () => {
      if (!document.hidden && !pending.current) void read(false)
    }
    const timer = live ? setInterval(refresh, 60_000) : undefined
    if (live) {
      window.addEventListener("focus", refresh)
      document.addEventListener("visibilitychange", refresh)
    }
    return () => {
      clearTimeout(start)
      clearInterval(timer)
      pending.current?.abort()
      window.removeEventListener("focus", refresh)
      document.removeEventListener("visibilitychange", refresh)
    }
  }, [enabled, read, live])

  const more = useCallback(() => {
    if (!pending.current && current.current?.nextCursor) void read(true)
  }, [read])
  const failed = failure?.key === key ? failure : undefined
  return {
    denied,
    /** Undefined until the first page of this query has arrived. */
    page: result?.key === key ? result.page : undefined,
    stale: result?.key === key && result.stale,
    loading: loading || (result?.key !== key && !failed),
    failure: failed ? failed.append ? "more" : "refresh" : "", message: failed?.message,
    more, refresh: () => latest.current(false), retry: () => read(failed?.append ?? false),
  }
}
