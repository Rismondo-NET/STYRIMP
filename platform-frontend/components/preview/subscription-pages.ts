import { inventorySubscriptions } from "../licenses/preview-fixtures"

export function subscriptionPreview() {
  let failAppend = true
  let failLookup = true
  let failOwnership = true
  return async (path: string, init?: RequestInit) => {
    // Like a real request, a read cancelled at once has no effect.
    await Promise.resolve()
    init?.signal?.throwIfAborted()
    performance.mark(path)
    const { pathname, searchParams } = new URL(path, location.origin)
    if (pathname.endsWith("/lookup")) {
      if (failLookup) {
        failLookup = false
        return new Response(null, { status: 503 })
      }
      const ids = searchParams.getAll("id")
      return Response.json(inventorySubscriptions.filter(s => ids.includes(s.partnerCenterSubscriptionId)))
    }
    if (pathname.endsWith("/ownership") && failOwnership) {
      failOwnership = false
      return new Response(null, { status: 503 })
    }
    const offset = Number(searchParams.get("cursor"))
    if (offset && failAppend) {
      failAppend = false
      return new Response(null, { status: 503 })
    }
    const search = searchParams.get("search")?.toLowerCase() ?? ""
    const matches = inventorySubscriptions.filter(s => s.friendlyName.toLowerCase().includes(search))
    const total = searchParams.get("status") === "suspended" ? 0 : matches.length
    return Response.json({ items: matches.slice(offset, Math.min(offset + 50, total)), total, current: inventorySubscriptions.length,
      counts: { active: matches.length, all: matches.length, deleted: 0, suspended: 0 },
      nextCursor: offset + 50 < total ? String(offset + 50) : null })
  }
}
