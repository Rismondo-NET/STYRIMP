import { useCallback, useEffect, useRef, useState } from "react"
import type { InventorySort } from "@/components/inventory/InventoryTable"
import type { RequestItem, RequestSender, View } from "./RequestsTable"

type Page = {
  items: RequestItem[]
  total: number
  counts: Record<string, number>
  linked: RequestItem | null
  nextCursor: string | null
}
const defaultSort = { key: "updated", descending: true }
const empty: Page = { items: [], total: 0, counts: {}, linked: null, nextCursor: null }
const base = "/api/v1/admin/requests/"

export function useRequestPages(enabled: boolean, view: View, requestId?: string, send: RequestSender = fetch) {
  const [sort, setSort] = useState(defaultSort)
  const query = new URLSearchParams({ ...view, sort: sort.key, direction: sort.descending ? "desc" : "asc" }).toString()
  const [result, setResult] = useState({ query: "", page: empty })
  const [failure, setFailure] = useState("")
  const [loading, setLoading] = useState(true)
  const pending = useRef<AbortController | null>(null)
  const current = useRef(empty)
  const page = result.query === query ? result.page : empty

  const read = useCallback(async (append: boolean) => {
    pending.current?.abort()
    const controller = new AbortController()
    pending.current = controller
    setLoading(true)
    setFailure("")
    const old = current.current
    // Refresh the loaded range atomically so a decision never collapses a long list back to page one.
    let cursor = append ? old.nextCursor : null
    const rows = new Map((append ? old.items : []).map(row => [row.id, row]))
    let linked = append ? old.linked : null
    let wanted = append ? 0 : old.items.length
    let restarted = false
    try {
      let data: Page
      for (;;) {
        const params = new URLSearchParams(query)
        if (cursor) params.set("cursor", cursor)
        else if (requestId) params.set("requestId", requestId)
        const response = await send(base + "page?" + params, { signal: controller.signal, cache: "no-store" })
        if (response.status === 400 && append && !restarted) {
          // A page mark expires when the server restarts. Read the list again, up to the page asked for.
          restarted = true
          cursor = null
          rows.clear()
          wanted = old.items.length + 1
          continue
        }
        if (!response.ok) throw new Error()
        data = await response.json()
        if (controller.signal.aborted) return
        if (!cursor) linked = data.linked
        for (const row of data.items) rows.set(row.id, row)
        cursor = data.nextCursor
        if (!cursor || rows.size >= wanted) break
      }
      current.current = { ...data, linked, items: Array.from(rows.values()) }
      setResult({ query, page: current.current })
    } catch {
      if (!controller.signal.aborted) setFailure(append ? "more" : "refresh")
    } finally {
      if (!controller.signal.aborted) {
        pending.current = null
        setLoading(false)
      }
    }
  }, [query, requestId, send])

  // A decision may finish after the user has already changed the search.
  const latest = useRef(read)
  useEffect(() => {
    latest.current = read
    if (!enabled) return
    current.current = empty
    const start = setTimeout(() => void read(false), 180)
    const refresh = () => {
      if (!document.hidden && !pending.current) void read(false)
    }
    const timer = setInterval(refresh, 60_000)
    window.addEventListener("focus", refresh)
    document.addEventListener("visibilitychange", refresh)
    return () => {
      clearTimeout(start)
      clearInterval(timer)
      pending.current?.abort()
      window.removeEventListener("focus", refresh)
      document.removeEventListener("visibilitychange", refresh)
    }
  }, [enabled, read])

  const more = useCallback(() => {
    if (!pending.current && current.current.nextCursor) void read(true)
  }, [read])
  const [exportError, setExportError] = useState("")
  const [exporting, setExporting] = useState(false)
  async function download(keys: string[]) {
    setExporting(true)
    setExportError("")
    try {
      const params = new URLSearchParams(query)
      params.set("columns", keys.join(","))
      const response = await send(base + "export?" + params, { cache: "no-store" })
      if (response.status === 400) {
        setExportError((await response.json()).message || "Requests could not be exported. Check your filters and try again.")
        return
      }
      if (!response.ok || !response.headers.get("content-type")?.startsWith("text/csv")) throw new Error()
      const link = document.createElement("a")
      link.href = URL.createObjectURL(await response.blob())
      link.download = "requests.csv"
      link.click()
      setTimeout(() => URL.revokeObjectURL(link.href), 1000)
    } catch {
      setExportError("Requests could not be exported. Check your filters and try again.")
    } finally {
      setExporting(false)
    }
  }
  if (!enabled) return
  return {
    ...page, loading: loading || (result.query !== query && !failure), failure, more,
    refresh: () => latest.current(false), retry: () => read(failure === "more"),
    order: { sort, change: (next?: InventorySort) => setSort(next ?? defaultSort) },
    download, exporting, exportError,
  }
}
