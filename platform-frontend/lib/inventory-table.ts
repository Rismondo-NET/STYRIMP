export const pageSize = 50
export const rowHeights = [48, 56, 64]

// Include a position only when two row actions would otherwise sound the same. It is the row's aria-rowindex,
// so it matches the row number a screen reader announces. The header is row 1.
export function rowSubjects<T>(rows: readonly T[], name: (row: T) => string) {
  const subjects = new Map<T, string>()
  const seen = new Set<string>()
  const repeated = new Set<string>()
  for (const row of rows) {
    const subject = name(row)
    if (seen.has(subject)) repeated.add(subject)
    seen.add(subject)
    subjects.set(row, subject)
  }
  // A table that sorts, filters or pages passes the position. Without one, the given order is the shown order.
  const order = new Map(rows.map((row, index) => [row, index + 2]))
  return (row: T, position = order.get(row)) => {
    const subject = subjects.get(row) ?? name(row)
    return position && repeated.has(subject) ? `${subject}, row ${position}` : subject
  }
}

export type ColumnSize = { key: string; width: number; min: number; max: number }
export type Layout = { keys: string[]; widths: Record<string, number>; height: number }
export type SortValue = string | number | null | undefined

export function parseLayout(raw: string | null, columns: ColumnSize[], fallback: Layout): Layout {
  if (!raw) return fallback
  try {
    const { keys, widths, height } = JSON.parse(raw)
    const known = new Map(columns.map(column => [column.key, column]))
    if (!Array.isArray(keys) || keys[0] !== fallback.keys[0] || new Set(keys).size !== keys.length ||
        keys.some(key => !known.has(key)) || !rowHeights.includes(height) ||
        !widths || typeof widths !== "object" || Array.isArray(widths)) return fallback
    for (const [key, width] of Object.entries(widths)) {
      const column = known.get(key)
      if (!column || typeof width !== "number" || !Number.isInteger(width) || width < column.min || width > column.max) return fallback
    }
    return { keys, widths, height }
  } catch {
    return fallback
  }
}

export function moveColumn(keys: string[], from: number, to: number) {
  if (from < 1 || to < 1 || from >= keys.length || to >= keys.length) return keys
  const next = keys.slice()
  next.splice(to, 0, next.splice(from, 1)[0])
  return next
}

// Reserve the checkbox and chevron before fitting. The first column always stays in the table.
// Everything after the first column without room is folded too, so the chosen order holds.
export function fitColumns<T extends ColumnSize>(columns: T[], widths: Layout["widths"], available: number) {
  const visible: { column: T; width: number }[] = []
  const folded: T[] = []
  let free = Math.max(0, available)
  for (const column of columns) {
    const width = widths[column.key] ?? column.width
    if (folded.length || (visible.length && width > free)) folded.push(column)
    else {
      visible.push({ column, width: Math.min(width, free) })
      free -= Math.min(width, free)
    }
  }
  const flexible = visible.filter(({ column }) => widths[column.key] == null)
  const stretch = flexible.length ? flexible : visible
  stretch.forEach((entry, i) => {
    const extra = Math.floor(free / (stretch.length - i))
    entry.width += extra
    free -= extra
  })
  return { visible, folded }
}

const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: "base" })

export function sortRows<T>(rows: T[], value: (row: T) => SortValue, descending: boolean) {
  const empty = (v: SortValue) => v == null || (typeof v === "string" ? !v.trim() : !Number.isFinite(v))
  return rows.map(row => ({ row, v: value(row) })).sort(({ v: a }, { v: b }) => {
    if (empty(a) || empty(b)) return Number(empty(a)) - Number(empty(b))
    const difference = typeof a === "number" && typeof b === "number" ? a - b : collator.compare(String(a), String(b))
    return descending ? -difference : difference
  }).map(entry => entry.row)
}

// Keep every status in the inventory visible while other filters narrow its count.
export function statusCategories<T>(all: T[], matching: T[], status: (row: T) => string, selected: string) {
  const values = new Set(all.map(status))
  const options = { "": "All", ...Object.fromEntries(Array.from(values, value => [value, value])) }
  const counts: Record<string, number> = Object.fromEntries(Array.from(values, value => [value, 0]))
  for (const row of matching) counts[status(row)]++
  counts[""] = matching.length
  const value = values.has(selected) ? selected : ""
  return { options, counts, value, initial: "", rows: value ? matching.filter(row => status(row) === value) : matching }
}
