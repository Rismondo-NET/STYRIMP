import type { DiscoveredCustomer } from "../../lib/partner-center-customers"

export function discoveryPage(url: string, source: DiscoveredCustomer[], inventory = false) {
  const params = new URL(url, "http://preview.invalid").searchParams
  const items = inventory ? Array.from({ length: 125 }, (_, i) => ({
    ...source[i % source.length], name: "Company " + String(i).padStart(3, "0"), tenantId: "tenant-" + i,
  })) : source
  const search = params.get("search")?.trim().toLowerCase() ?? ""
  const status = params.get("status")
  const relationship = params.get("relationship")
  const matching = items.filter(row => (!status || row.status === status) && (!relationship || row.relationship?.split(", ").includes(relationship))
    && [row.name, row.domain, row.tenantId].some(value => value?.toLowerCase().includes(search)))
  const views = { "": matching, local: matching.filter(row => row.customerId), other: matching.filter(row => !row.customerId),
    duplicates: matching.filter(row => row.possibleDuplicate) }
  const counts = Object.fromEntries(Object.entries(views).map(([key, rows]) => [key, rows.length]))
  const rows = views[(params.get("view") || "") as keyof typeof views]
  const sort = params.get("sort") || "customer"
  const value = (row: DiscoveredCustomer) => ({ customer: row.name || row.tenantId, status: row.status || "Not in STYRIMP",
    tenant: row.tenantId, domain: row.domain, relationship: row.relationship, duplicate: row.duplicateReason } as Record<string, string | null>)[sort]
  const direction = params.get("direction") === "desc" ? -1 : 1
  rows.sort((a, b) => Number(!value(a)) - Number(!value(b)) || direction * (value(a) ?? "").localeCompare(value(b) ?? "") || a.tenantId.localeCompare(b.tenantId))
  const start = Number(params.get("cursor"))
  return { counts, available: items.length, total: rows.length, readAt: "2026-04-21T02:30:00Z",
    relationships: [...new Set(items.flatMap(row => row.relationship?.split(", ") ?? []))],
    items: rows.slice(start, start + 50).map(row => ({ ...row, id: row.tenantId })),
    nextCursor: start + 50 < rows.length ? String(start + 50) : null }
}
