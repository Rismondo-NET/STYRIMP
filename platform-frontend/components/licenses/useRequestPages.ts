import { useState } from "react"
import type { InventorySort } from "@/components/inventory/InventoryTable"
import { useServerPages, type ServerPage } from "@/components/inventory/useServerPages"
import { useAnswerTime } from "@/lib/server-clock"
import type { RequestItem, RequestSender, View } from "./RequestsTable"

type Page = ServerPage<RequestItem> & { linked: RequestItem | null; types?: string[]; hasActions?: boolean
  /** Open requests without search and type filter. */
  standing?: { waiting: number; approved: number } }
const defaultSort = { key: "updated", descending: true }
const empty: Page = { items: [], total: 0, counts: {}, linked: null, nextCursor: null }

export function useRequestPages(base: string, view: View, requestId?: string, send: RequestSender = fetch, enabled = true) {
  const [sort, setSort] = useState(defaultSort)
  const query = new URLSearchParams({ ...view, sort: sort.key, direction: sort.descending ? "desc" : "asc" }).toString()
  const [serverTime, read] = useAnswerTime(send)
  const { page = empty, ...pages } = useServerPages<RequestItem, Page>(base + "page", query, read,
    { enabled, first: requestId ? new URLSearchParams({ requestId }).toString() : "" })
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
  return {
    ...page, ...pages, serverTime,
    order: { sort, change: (next?: InventorySort) => setSort(next ?? defaultSort) },
    download, exporting, exportError,
  }
}
