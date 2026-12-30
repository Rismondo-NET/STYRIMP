export type Count = { state: "unknown" | "absent" | "present"; quantity: number | null }
type Reading = { month: string; readAt: string; early: boolean; soFar: boolean }
export type Change = { skuKey: string | null; name: string; before: Count; after: Count; delta: number | null }
export type Comparison = { months: string[]; before: Reading | null; after: Reading | null; rows: Change[]; note?: string | null }

export function seats(value: Count) {
  if (value.state === "absent") return "Not present"
  return value.state === "unknown" || value.quantity == null ? "Unknown" : value.quantity.toLocaleString("de-AT")
}

export function change(delta: number | null) {
  if (delta == null) return "Unknown"
  if (delta === 0) return "No change"
  return (delta > 0 ? "+" : "−") + Math.abs(delta).toLocaleString("de-AT")
}

export function spokenChange(delta: number) {
  return Math.abs(delta).toLocaleString("de-AT") + (delta > 0 ? " more" : " fewer")
}

export function totals(rows: Change[]) {
  let before = 0, after = 0, unknown = 0
  for (const row of rows) {
    if (row.before.quantity == null || row.after.quantity == null || row.delta == null) unknown++
    else {
      before += row.before.quantity
      after += row.after.quantity
    }
  }
  return unknown ? { unknown } : { unknown, before, after, delta: after - before }
}
