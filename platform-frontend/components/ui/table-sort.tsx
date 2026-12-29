"use client"

import { ArrowDown, ArrowUp, ArrowUpDown } from "lucide-react"
import { useState } from "react"

type Sort = { column: string; descending: boolean }
type Value = string | number | null | undefined

export function useTableSort(initial?: Sort) {
  const [sort, setSort] = useState(initial)
  function header(column: string, label: string) {
    const active = sort?.column === column
    const Icon = !active ? ArrowUpDown : sort.descending ? ArrowDown : ArrowUp
    return <th scope="col" aria-sort={active ? sort.descending ? "descending" : "ascending" : undefined}>
      <button type="button" className="table-sort-button" onClick={() => setSort({ column, descending: active && !sort.descending })}>
        {label}<span className="table-sort-indicator"><Icon aria-hidden="true" /></span>
      </button>
    </th>
  }

  function order<T>(items: T[], columns: Record<string, (item: T) => Value>): T[] {
    if (!sort || !columns[sort.column]) return items
    const value = columns[sort.column]
    return [...items].sort((a, b) => {
      const x = value(a), y = value(b)
      if (x == null || y == null) return Number(x == null) - Number(y == null)
      const difference = typeof x === "number" && typeof y === "number" ? x - y : String(x).localeCompare(String(y), undefined, { numeric: true, sensitivity: "base" })
      return sort.descending ? -difference : difference
    })
  }
  return { header, order }
}
