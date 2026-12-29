export const kinds = { added: "Added", removed: "Removed", repriced: "Repriced", ambiguous: "Cannot be compared" }
export type Kind = keyof typeof kinds
export type Change = {
  offer: { productId: string; skuId: string; termDuration: string; billingPlan: string; segment: string; currency: string; tierMin: number | null; tierMax: number | null }
  productTitle: string; skuTitle: string; kind: Kind
  oldCost: number | null; newCost: number | null; difference: number | null; percent: number | null
  oldErp: number | null; newErp: number | null
}
export type Comparison = { comparable: false } | {
  comparable: true; oldDate: string; newDate: string; against: string; totals: Record<Kind, number>
  page: number; pageSize: number; total: number; items: Change[]
}
export type Filters = { kind: string; search: string; page: number; against?: string }

export function comparisonPath(id: string, { against, kind, search, page }: Filters) {
  const params = new URLSearchParams({ page: String(page) })
  if (against) params.set("against", against)
  if (kind) params.set("kind", kind)
  if (search.trim()) params.set("search", search.trim())
  return `/lists/${encodeURIComponent(id)}/changes?${params}`
}

export function amount(value: number | null, signed = false) {
  return value === null ? "—" : value.toLocaleString("de-AT", {
    minimumFractionDigits: 2, maximumFractionDigits: 8, signDisplay: signed ? "exceptZero" : "auto",
  })
}

export function previewComparison(id: string, rows: Change[], { kind, search, page, against }: Filters): Comparison {
  if (id === "DE" || id === "november") return { comparable: false }
  const totals = { added: 0, removed: 0, repriced: 0, ambiguous: 0 }
  const filtered = rows.filter(row => {
    totals[row.kind]++
    return (!kind || row.kind === kind) && [row.productTitle, row.skuTitle, row.offer.productId, row.offer.skuId]
      .some(text => text.toLowerCase().includes(search.trim().toLowerCase()))
  })
  return { comparable: true, totals, against: against ?? "november", oldDate: id === "AT" ? "2026-11-30" : "2026-12-27",
    newDate: "2026-12-27", page, pageSize: 50, total: filtered.length, items: filtered.slice((page - 1) * 50, page * 50) }
}
