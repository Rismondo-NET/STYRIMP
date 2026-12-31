"use client"

import { useContext, useState, type ReactNode } from "react"
import { ConsoleUserId } from "@/components/AlertProvider"
import { statusCategories } from "@/lib/inventory-table"
import { InventoryTable, type Column } from "./InventoryTable"

/** Settings lists are returned in full. Search and count before the shared table limits rendering. */
export function SettingsInventory<T extends { id: string }>({ table, label, noun, rows, columns, keys, category,
  status, icon, secondary, details, busy, actions, guardClose }: {
  table: string; label: string; noun: string; rows: T[]; columns: Column<T>[]; keys?: string[]
  category: string; status: (row: T) => string; icon: ReactNode; secondary: (row: T) => ReactNode
  details: (row: T, close: () => void) => ReactNode; busy?: boolean
  /** Buttons in the footer of the details, beside Close. */
  actions?: (row: T, close: () => void) => ReactNode
  /** Decides whether the person may close the details, for example while they hold typed input. */
  guardClose?: (close: () => void) => void
}) {
  const userId = useContext(ConsoleUserId)
  const [search, setSearch] = useState("")
  const [view, setView] = useState("")
  const term = search.trim().toLowerCase()
  const matching = term ? rows.filter(row => columns.some(column => column.text(row)?.toLowerCase().includes(term))) : rows
  const filter = statusCategories(rows, matching, status, view)
  return <InventoryTable noun={noun} label={label} storageKey={`styrimp:inventory:${table}:${userId}`}
    selectable={false} rows={filter.rows} columns={columns} detailRows={rows} details={details} actions={actions} detailBusy={busy} guardClose={guardClose}
    defaults={{ keys: keys ?? columns.map(column => column.key), widths: {}, height: 56 }}
    category={{ ...filter, label: category, change: setView }} filters={[]}
    identity={row => ({ icon, secondary: secondary(row) })}
    search={search} placeholder={`Search ${noun}`} onSearch={setSearch} clear={() => { setSearch(""); setView("") }}
    empty={<p className="empty-panel">No matching {noun}. Try another search or clear the filters.</p>} />
}
