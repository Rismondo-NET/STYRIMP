import { useServerPages, type ServerPage } from "@/components/inventory/useServerPages"
import { pageQuery, toolRoot, type ChangeRequest, type View } from "@/lib/change-requests"

export type ChangeSender = (path: string, init?: RequestInit) => Promise<Response>

/** The list of change requests. The server counts by status and keeps the newest first, so the table does not sort. */
export function useChangePages(audience: "admin" | "customer", view: View, customerId: string | undefined, send: ChangeSender = fetch) {
  const { page, ...pages } = useServerPages<ChangeRequest, ServerPage<ChangeRequest>>(
    toolRoot(audience, customerId), pageQuery(view, audience === "admin" ? customerId : undefined), send)
  return { items: page?.items ?? [], counts: page?.counts, nextCursor: page?.nextCursor ?? null, ...pages }
}
