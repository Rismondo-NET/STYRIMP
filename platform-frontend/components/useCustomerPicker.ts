import { useCallback } from "react"
import { filterSwitcherCustomers, type SwitcherCustomer } from "@/lib/customer-switcher"
import { useServerPages, type ServerPage } from "./inventory/useServerPages"

export function useCustomerPicker(open: boolean, search: string, preview?: readonly SwitcherCustomer[], mode = "picker") {
  const fixture = useCallback(async (path: string) => {
    performance.mark(path)
    const query = new URL(path, "http://preview.invalid").searchParams
    const rows = filterSwitcherCustomers(preview ?? [], query.get("search") ?? "")
    const start = Number(query.get("cursor"))
    return Response.json({ items: rows.slice(start, start + 50), total: rows.length, counts: { all: rows.length },
      nextCursor: start + 50 < rows.length ? String(start + 50) : null })
  }, [preview])
  const local = preview && preview.length <= 50
  const server = useServerPages<SwitcherCustomer, ServerPage<SwitcherCustomer>>("/api/v1/admin/customers/picker",
    new URLSearchParams({ search: search.slice(0, 256), mode }).toString(), preview ? fixture : fetch, { enabled: open && !local, live: false })
  const items = local ? filterSwitcherCustomers(preview, search) : server.page?.items ?? []
  function scroll(event: React.UIEvent<HTMLElement>) {
    const node = event.currentTarget
    if (server.page?.nextCursor && !server.loading && !server.failure && node.scrollHeight - node.clientHeight - node.scrollTop < 120)
      server.more()
  }
  // Undefined until the customers of this search have arrived.
  const total = local ? preview.length : server.page?.total
  return { items, total, scroll, retry: server.retry, failure: server.failure, loading: !local && server.loading }
}
