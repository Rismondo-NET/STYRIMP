"use client"

import { useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode, type RefObject } from "react"
import { ArrowDown, ArrowUp, ChevronRight, Columns3, Copy, Filter, GripVertical, Trash2, X } from "lucide-react"
import { Button } from "@/components/ui/button"
import { Match, SearchField } from "@/components/ui/search"
import { OverlayGuardContext } from "@/components/ui/overlay-guard"
import { useBackdropDismiss } from "@/components/ui/useBackdropDismiss"
import { rememberOpener, returnFocus } from "@/lib/opener"
import { fitColumns, moveColumn, pageSize, parseLayout, rowHeights, sortRows, type ColumnSize, type Layout, type SortValue } from "@/lib/inventory-table"
import { InventoryBody } from "./InventoryBody"
import styles from "./inventory.module.css"

export type Column<T> = ColumnSize & {
  label: string
  text: (row: T) => string | null | undefined
  sort?: (row: T) => SortValue
  /** False for a column with actions. */
  sortable?: false
  /** `position` is the row's aria-rowindex, for names that have to tell equal rows apart. */
  cell?: (row: T, position?: number) => ReactNode
}

/** The narrowest each header can be without breaking a word. Measured with the font in use, so it holds for any system font. */
function useHeaderFloors<T>(root: RefObject<HTMLElement | null>, columns: Column<T>[], space: number) {
  const [floors, setFloors] = useState<Record<string, number>>({})
  const labels = columns.map(column => `${column.key}\u0000${column.label}\u0000${column.sortable !== false}`).join("\n")
  useLayoutEffect(() => {
    const node = root.current
    const context = document.createElement("canvas").getContext("2d")
    if (!node || !context) return
    let live = true
    const measure = () => {
      if (!live) return
      context.font = getComputedStyle(node).font
      // On narrow or touch screens the header button leaves room for the 44px resize handle.
      const handle = matchMedia("(pointer: coarse), (max-width: 700px)").matches ? 28 : 0
      const next = Object.fromEntries(labels.split("\n").map(line => {
        const [key, label, sortable] = line.split("\u0000")
        const word = Math.max(0, ...label.split(/\s+/).map(part => context.measureText(part).width))
        return [key, Math.ceil(word) + 32 + (sortable === "false" ? 0 : 17) + handle]
      }))
      setFloors(previous => Object.keys(next).every(key => previous[key] === next[key]) && Object.keys(previous).length === Object.keys(next).length ? previous : next)
    }
    measure()
    void document.fonts?.ready.then(measure)
    return () => { live = false }
  }, [root, labels, space])
  return floors
}

export type InventorySort = { key: string; descending: boolean }
type Choice = { label: string; value: string; change: (value: string) => void; options: Record<string, string> }
/** A filter with several values at once, any of which matches. Checkboxes in the filter menu, one removable label per value. */
type Multi = { label: string; values: string[]; change: (values: string[]) => void; options: [value: string, label: string][]; chip: (value: string) => string
  /** Why no further value can be chosen, when the filter is full. The empty value stays available. */
  full?: string | false }
type Props<T> = {
  noun: string
  label: string
  storageKey: string
  rows: T[]
  /** More local rows are arriving. Defer the chosen sort until the list is complete. */
  partial?: boolean
  /** Server count when only a page of matching rows has loaded. */
  total?: number
  server?: {
    loading: boolean
    failure: string
    /** What the server said about the failure. */
    message?: string
    nextCursor: string | null
    more: () => void
    retry: () => void
    /** Set while the provider asked to wait: the retry is locked and shows this text. */
    waiting?: boolean
    label?: string
    exportControl?: (keys: string[]) => ReactNode
  }
  /** All matching local rows in display order, before rendering is limited. */
  localExport?: (rows: T[], keys: string[]) => ReactNode
  columns: Column<T>[]
  defaults: Layout
  identity: (row: T) => { icon: ReactNode; secondary: ReactNode; copy?: string }
  category: Choice & { counts: Record<string, number>; initial: string }
  filters: Choice[]
  multi?: Multi[]
  search: string
  placeholder: string
  onSearch: (value: string) => void
  clear: () => void
  empty: ReactNode
  detailRows?: T[]
  /** Keep an open drawer when a server refresh moves its row outside the loaded range. */
  retainDetail?: boolean
  details: (row: T, close: () => void) => ReactNode
  detailBusy?: boolean
  /** Takes over Close and Escape of the details. It calls close when the input there may go. */
  guardClose?: (close: () => void) => void
  selectable?: boolean
  selection?: { rows: T[]; ids: Set<string>; change: (ids: string[]) => void; actions: ReactNode }
  order?: { sort: InventorySort; change: (sort?: InventorySort) => void }
  actions?: (row: T, close: () => void, position?: number) => ReactNode
  onSelectedView?: (enabled: boolean) => void
  initialSort?: InventorySort
  /** The row whose details are open at the start, for a link to one item. */
  opened?: string
}

export function CopyValue({ value, label, showLabel }: { value: string; label: string; showLabel?: boolean }) {
  const [message, setMessage] = useState("")
  useEffect(() => {
    if (!message) return
    const timer = setTimeout(() => setMessage(""), 3000)
    return () => clearTimeout(timer)
  }, [message])
  return <button type="button" className={showLabel ? `${styles.copy} summary-link` : styles.copy} aria-label={`Copy ${label}`} onClick={async () => {
    try {
      await navigator.clipboard.writeText(value)
      setMessage("Copied")
    } catch {
      setMessage("Could not copy. Select the text and copy it manually.")
    }
  }}>
    <Copy size={15} />{showLabel && `Copy ${label}`}<span role="status">{message}</span>
  </button>
}

/** A click on the backdrop closes it like Close does, unless work is running or typed input would be lost. */
export function Drawer({ title, children, footer, close, busy, dirty }: { busy?: boolean; dirty?: boolean; title: string; children: ReactNode; footer: ReactNode; close: () => void }) {
  const ref = useRef<HTMLDialogElement>(null)
  const { props: dismiss, registry } = useBackdropDismiss({ close, busy, dirty })
  useLayoutEffect(() => {
    const dialog = ref.current!
    const opener = rememberOpener()
    // A scrollable heading can otherwise become the first focusable element.
    dialog.querySelector("header button")?.setAttribute("autofocus", "")
    dialog.showModal()
    return () => { dialog.close(); returnFocus(opener) }
  }, [])
  return <dialog ref={ref} className={styles.drawer} aria-label={title} tabIndex={-1} {...dismiss} onCancel={event => { event.preventDefault(); if (!busy) close() }}>
    <header role="none"><h2 title={title}>{title}</h2><Button variant="ghost" aria-label="Close" disabled={busy} onClick={close}><X size={20} /></Button></header>
    <OverlayGuardContext value={registry}>
      <article>{children}</article>
      <footer role="none">{footer}</footer>
    </OverlayGuardContext>
  </dialog>
}

function Editor({ columns, layout, defaults, apply, close }: {
  columns: (ColumnSize & { label: string })[]; layout: Layout; defaults: Layout; apply: (layout: Layout) => void; close: () => void
}) {
  const [draft, setDraft] = useState(layout)
  const drag = useRef<number | null>(null)
  const update = (keys: string[]) => setDraft({ ...draft, keys })
  const move = (from: number, to: number) => update(moveColumn(draft.keys, from, to))
  return <Drawer title="Edit columns" close={close} dirty={JSON.stringify(draft) !== JSON.stringify(layout)} footer={<>
    <Button variant="ghost" onClick={() => setDraft(defaults)}>Restore defaults</Button>
    <Button variant="outline" onClick={close}>Cancel</Button>
    <Button onClick={() => { apply(draft); close() }}>Apply</Button>
  </>}>
    {draft.keys.map((key, index) => {
      const label = columns.find(c => c.key === key)!.label
      return <div key={key} draggable={index > 0} onDragStart={event => {
        drag.current = index
        event.dataTransfer.setData("text/plain", key)
      }} onDragEnd={() => { drag.current = null }} onDragOver={event => event.preventDefault()} onDrop={event => {
        event.preventDefault()
        if (drag.current != null) move(drag.current, index)
        drag.current = null
      }}>
        {index > 0 && <GripVertical size={16} />}<span>{label}</span>
        {index === 0 ? "Pinned" : <>
          <Button variant="ghost" aria-label={`Move up ${label}`} disabled={index === 1} onClick={() => move(index, index - 1)}><ArrowUp size={16} /></Button>
          <Button variant="ghost" aria-label={`Move down ${label}`} disabled={index === draft.keys.length - 1} onClick={() => move(index, index + 1)}><ArrowDown size={16} /></Button>
          <Button variant="ghost" aria-label={`Remove ${label}`} onClick={() => update(draft.keys.filter(k => k !== key))}><Trash2 size={16} /></Button>
        </>}
      </div>
    })}
    <select className="ui-input" aria-label="Add column" value="" disabled={draft.keys.length === columns.length}
      onChange={event => update([...draft.keys, event.target.value])}>
      <option value="" disabled>＋ Add column</option>
      {columns.filter(c => !draft.keys.includes(c.key)).map(c => <option key={c.key} value={c.key}>{c.label}</option>)}
    </select>
    <label>Row height
      <select className="ui-input" value={draft.height} onChange={event => setDraft({ ...draft, height: Number(event.target.value) })}>
        {rowHeights.map(height => <option key={height} value={height}>{height} px</option>)}
      </select>
    </label>
  </Drawer>
}

function Toolbar<T>({ props, edit, count }: { props: Props<T>; edit: () => void; count: number }) {
  const { category, filters, search, noun, placeholder, onSearch, clear, columns } = props
  const multi = props.multi ?? []
  const controls = useRef<HTMLDivElement>(null)
  const bar = useRef<HTMLDivElement>(null)
  const removedChip = useRef<{ index: number; button: HTMLButtonElement } | null>(null)
  const searchField = () => controls.current?.querySelector<HTMLInputElement>("input[type=search]")
  const chips = [
    ...(search ? [{ label: search, remove: () => onSearch("") }] : []),
    ...[category, ...filters].filter(f => f.value !== (f === category ? category.initial : "")).map(f => ({
      label: f.options[f.value], remove: () => f.change(f === category ? category.initial : ""),
    })),
    ...multi.flatMap(m => m.values.map(value => ({ label: m.chip(value), remove: () => m.change(m.values.filter(entry => entry !== value)) }))),
  ]
  useLayoutEffect(() => {
    if (!removedChip.current) return
    const { index, button } = removedChip.current
    removedChip.current = null
    if (document.activeElement !== button && (button.isConnected || document.activeElement !== document.body)) return
    // The following chip takes this position. At the end, step back to the previous one.
    const next = bar.current?.children[Math.min(index, chips.length - 1)]
    if (next instanceof HTMLElement) next.focus()
    else (controls.current?.querySelector("summary") ?? searchField())?.focus()
  }, [chips.length])
  return <>
    <div className={styles.toolbar}>
      <div className={styles.categories} role="group" aria-label={category.label}>
        {Object.entries(category.options).map(([key, label]) => <button key={key} type="button" aria-pressed={key === category.value}
          onClick={() => category.change(key)}>{label} <span>{category.counts[key]}</span></button>)}
      </div>
      <div ref={controls} className={styles.controls}>
        <SearchField className={styles.search} label={`Search ${noun}`} placeholder={placeholder} value={search} onChange={onSearch} />
        {filters.length + multi.length > 0 && <details onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) event.currentTarget.open = false }}
          onKeyDown={event => {
            if (event.key === "Escape") {
              event.currentTarget.open = false
              event.currentTarget.querySelector("summary")?.focus()
            }
          }}>
          <summary className="ui-button ui-button-outline"><Filter size={16} /> Add filter</summary>
          <div>{filters.map(filter => <label key={filter.label}>{filter.label}
            <select className="ui-input" value={filter.value} onChange={event => {
              filter.change(event.target.value)
              const menu = event.target.closest("details")!
              menu.open = false
              menu.querySelector("summary")?.focus()
            }}>
              {Object.entries(filter.options).map(([key, label]) => <option key={key} value={key}>{label}</option>)}
            </select>
          </label>)}
          {multi.map(m => <fieldset key={m.label}><legend>{m.label}</legend>
            <div>{m.options.map(([key, label]) => <label key={key}>
              <input type="checkbox" checked={m.values.includes(key)} disabled={!!m.full && key !== "" && !m.values.includes(key)} onChange={event => m.change(event.target.checked ? [...m.values, key] : m.values.filter(entry => entry !== key))} />{label}
            </label>)}</div>
            {m.full && <p role="status">{m.full}</p>}
          </fieldset>)}</div>
        </details>}
        <Button variant="outline" onClick={edit}><Columns3 size={16} /> Columns {count}/{columns.length}</Button>
      </div>
    </div>
    {chips.length > 0 && <div ref={bar} className={styles.bar}>
      {chips.map(({ label, remove }, i) => <Button variant="outline" key={i} aria-label={`Remove filter ${label}`} onClick={event => {
        removedChip.current = document.activeElement === event.currentTarget ? { index: i, button: event.currentTarget } : null
        remove()
      }}>{label}<X size={14} /></Button>)}
      <Button variant="ghost" onClick={() => {
        searchField()?.focus()
        clear()
      }}>Clear filters</Button>
    </div>}
  </>
}

function subscribe(listener: () => void) {
  window.addEventListener("storage", listener)
  return () => window.removeEventListener("storage", listener)
}

// The header cells stick to the top. The thead element itself scrolls away with the table.
function inSight(row: Element) {
  const bounds = row.getBoundingClientRect()
  const header = row.closest("table")?.querySelector("th")?.getBoundingClientRect().bottom ?? 0
  return bounds.top >= header - 1 && bounds.bottom <= window.innerHeight + 1
}

// Keep focus on a persistent heading or status while the retry button is gone.
// A user who moved on during the request keeps their new focus.
export function useRetryFocus<T extends HTMLElement = HTMLHeadingElement>(server?: { loading: boolean; failure: string; retry: () => void }) {
  const surface = useRef<HTMLDivElement>(null)
  const anchor = useRef<T>(null)
  const pending = useRef<string | null>(null)
  useLayoutEffect(() => {
    const selector = pending.current
    if (!selector || server?.loading) return
    pending.current = null
    const restore = () => {
      if (document.activeElement !== anchor.current) return
      const target = surface.current?.querySelector<HTMLElement>(server?.failure ? ":scope > [role=alert] button:enabled" : selector)
      target?.focus({ preventScroll: true })
      target?.scrollIntoView({ block: "nearest" })
      return target
    }
    // The bounded body may mount the new rows in a second layout pass.
    if (!restore() && !server?.failure) {
      const frame = requestAnimationFrame(restore)
      return () => cancelAnimationFrame(frame)
    }
  })
  function retry(selector = "input[type=search]") {
    pending.current = selector
    anchor.current?.focus({ preventScroll: true })
    server?.retry()
  }
  return { surface, anchor, retry }
}

export function InventoryTable<T extends { id: string }>(props: Props<T>) {
  const { storageKey, columns, defaults, rows, category, filters, search, noun, onSelectedView, selection, order, server } = props
  const saved = useSyncExternalStore(subscribe, () => {
    try { return localStorage.getItem(storageKey) } catch { return null }
  }, () => null)
  const [localLayout, setLayout] = useState<Layout>()
  const layout = localLayout ?? parseLayout(saved, columns, defaults)
  const [editing, setEditing] = useState(false)
  const [active, setActive] = useState(props.opened)
  const [lastOpened, setLastOpened] = useState(props.opened)
  if (server && props.opened && lastOpened !== props.opened) {
    setLastOpened(props.opened)
    setActive(props.opened)
  }
  const [localSort, setLocalSort] = useState(props.initialSort)
  const sort = order?.sort ?? localSort
  const setSort = order?.change ?? setLocalSort
  const [limit, setLimit] = useState(pageSize)
  const [partialFocus, setPartialFocus] = useState<string>()
  const followFocus = useRef(true)
  const [localIds, setSelected] = useState(new Set<string>())
  const selected = selection?.ids ?? localIds
  const [only, setOnly] = useState(false)
  const [space, setSpace] = useState(0)
  const { surface, anchor: end, retry } = useRetryFocus<HTMLDivElement>(server)
  const [launched, setLaunched] = useState<string>()
  const emptyFocus = useRef<HTMLElement | null>(null)
  const query = JSON.stringify([category.value, filters.map(f => f.value), props.multi?.map(m => m.values), search, sort])
  const [previous, setPrevious] = useState(query)
  const inView = rows.filter(row => selected.has(row.id))
  const selectedRows = selection?.rows ?? inView
  const outside = selectedRows.length - inView.length
  const [snapshot, setSnapshot] = useState<T>()
  const current = (props.detailRows ?? (only ? selectedRows : rows)).find(row => row.id === active)
  const item = current ?? (props.retainDetail && active && snapshot?.id === active ? snapshot : undefined)
  if (props.retainDetail && current && current !== snapshot) setSnapshot(current)
  if (!active && snapshot) setSnapshot(undefined)
  if (query !== previous) {
    setPrevious(query)
    setLimit(pageSize)
  }
  if (!selection && selectedRows.length !== selected.size) {
    setSelected(new Set(selectedRows.map(row => row.id)))
  }
  if (only && !selectedRows.length) setOnly(false)
  if (active && !item) setActive(undefined)

  useEffect(() => {
    onSelectedView?.(only)
    return () => onSelectedView?.(false)
  }, [only, onSelectedView])
  useLayoutEffect(() => {
    const node = surface.current!
    setSpace(node.clientWidth)
    const observer = new ResizeObserver(() => setSpace(node.clientWidth))
    observer.observe(node)
    return () => observer.disconnect()
  }, [surface])
  function apply(next: Layout) {
    setLayout(next)
    if (sort && !next.keys.includes(sort.key)) setSort(undefined)
    try { localStorage.setItem(storageKey, JSON.stringify(next)) } catch { /* Keep the in-memory layout. */ }
  }

  const ordered = useMemo(() => {
    if (order) return rows
    const column = columns.find(c => c.key === sort?.key)
    return sort && column ? sortRows(rows, column.sort ?? column.text, sort.descending) : rows
  }, [columns, rows, sort, order])
  const results = only ? selection?.rows ?? ordered.filter(row => selected.has(row.id)) : ordered
  // The final sort can move a focused device beyond the local page boundary.
  if (partialFocus && !props.partial) {
    setPartialFocus(undefined)
    const index = results.findIndex(row => row.id === partialFocus)
    if (index >= limit - 1) setLimit(index + 2)
  }
  // Someone who scrolled away from the focused row keeps their place when the final sort moves it.
  useEffect(() => {
    if (!props.partial) return
    const check = () => {
      const target = surface.current?.querySelector("tbody :focus")
      if (target) followFocus.current = inSight(target)
    }
    window.addEventListener("scroll", check, { passive: true })
    return () => window.removeEventListener("scroll", check)
  }, [props.partial, surface])
  useLayoutEffect(() => {
    if (props.partial !== false || !followFocus.current) return
    const target = surface.current?.querySelector("tbody :focus")
    if (!target) return
    const frame = requestAnimationFrame(() => {
      if (document.activeElement === target && !inSight(target)) target.scrollIntoView({ block: "center" })
    })
    return () => cancelAnimationFrame(frame)
  }, [props.partial, surface])
  const shown = server && !only ? results : results.slice(0, limit)
  const all = shown.length > 0 && shown.every(row => selected.has(row.id))
  function select(targets: T[], checked: boolean) {
    const next = new Set(selected)
    for (const row of targets) {
      if (checked) next.add(row.id)
      else next.delete(row.id)
    }
    if (selection) selection.change([...next])
    else setSelected(next)
    if (!next.size) setOnly(false)
  }
  const paged = Boolean(server && !only)
  const unknownTotal = props.partial || (paged && props.total == null && (server?.loading || server?.nextCursor || server?.failure))
  const rowCount = unknownTotal ? -1 : (only ? results.length : props.total ?? results.length) + 1
  const loadNext = !only && server?.nextCursor && !server.loading && !server.failure ? server.more : undefined
  useEffect(() => {
    if (!space || (paged ? !loadNext : limit >= results.length)) return
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) {
        observer.disconnect()
        if (loadNext) loadNext()
        else setLimit(n => n + pageSize)
      }
    }, { rootMargin: "400px" })
    observer.observe(end.current!)
    return () => observer.disconnect()
  }, [limit, results.length, query, space, paged, loadNext, end])

  // Some lists also offer Clear filters in their empty state.
  useLayoutEffect(() => {
    if (emptyFocus.current && !emptyFocus.current.isConnected && document.activeElement === document.body)
      surface.current?.querySelector<HTMLInputElement>("input[type=search]")?.focus()
    emptyFocus.current = null
  }, [query, surface])

  const selectable = props.selectable !== false
  const reserved = selectable ? 82 : 38
  const available = space - reserved
  // A header word never breaks in the middle. A column is at least as wide as its longest word, the sort arrow and the padding.
  const floors = useHeaderFloors(surface, columns, space)
  const sized = layout.keys.map(key => {
    const column = columns.find(c => c.key === key)!
    const floor = floors[key] ?? 0
    return floor > column.min ? { ...column, width: Math.max(column.width, floor), min: floor, max: Math.max(column.max, floor) } : column
  })
  const widths = Object.fromEntries(Object.entries(layout.widths).map(([key, width]) => [key, Math.max(width, floors[key] ?? 0)]))
  const { visible, folded } = fitColumns(sized, widths, available)
  // A column may grow only as far as the others keep their place in the table.
  const spare = available - visible.reduce((sum, { column }) => sum + (widths[column.key] ?? column.width), 0)
  const cell = (column: Column<T>, row: T, position: number) => column.cell ? column.cell(row, position) : column.text(row) || "—"
  // A row that has left the shown list has no row number.
  const position = (item: T) => { const index = shown.findIndex(row => row.id === item.id); return index < 0 ? undefined : index + 2 }
  const close = () => {
    setLaunched(active)
    setActive(undefined)
  }
  const dismiss = () => props.guardClose ? props.guardClose(close) : close()
  // A saved change can move the launching row out of the current category, now or after the next read.
  const removed = !active && launched !== undefined && !shown.some(row => row.id === launched)
  useEffect(() => {
    if (removed && document.activeElement === document.body)
      surface.current?.querySelector<HTMLButtonElement>("button[aria-pressed=true]")?.focus({ preventScroll: true })
  }, [removed, surface])
  return <div className={styles.root} ref={surface} onFocusCapture={event => {
    emptyFocus.current = !shown.length ? event.target : null
    if (props.partial) {
      const row = event.target.closest("tbody tr[aria-rowindex]")
      followFocus.current = true
      setPartialFocus(row ? shown[Number(row.getAttribute("aria-rowindex")) - 2]?.id : undefined)
    }
  }}>
    {server?.exportControl?.(layout.keys)}
    {!server && props.localExport?.(results, layout.keys)}
    <Toolbar props={props} count={layout.keys.length} edit={() => setEditing(true)} />
    {selectedRows.length > 0 && <div className={styles.bar}>
      <span role="status">{selectedRows.length} selected{outside > 0 && ` (${outside} outside this view)`}</span>
      {selection?.actions}
      <Button variant="outline" onClick={() => setOnly(!only)}>{only ? "Show all results" : "Show selected"}</Button>
      <Button variant="ghost" onClick={() => {
        const target = rows.length && selectable ? "thead [data-selection] input" : "input[type=search]"
        surface.current?.querySelector<HTMLInputElement>(target)?.focus()
        if (selection) selection.change([])
        else select(selectedRows, false)
      }}>Clear selection</Button>
    </div>}
    {!space ? <p>Loading {noun}...</p> : <table aria-label={props.label} aria-rowcount={rowCount} data-height={layout.height}>
      <thead><tr aria-rowindex={1}>
        {selectable && <th data-selection><label><input type="checkbox" aria-label={`Select loaded ${noun}`} checked={all} disabled={!shown.length}
          ref={node => { if (node) node.indeterminate = !all && shown.some(row => selected.has(row.id)) }}
          onChange={() => select(shown, !all)} /></label></th>}
        {visible.map(({ column, width }) => {
          const { key, label, min } = column
          const max = Math.max(min, Math.min(column.max, (widths[key] ?? column.width) + spare))
          const current = sort?.key === key
          const resize = (size: number) => apply({ ...layout, widths: { ...layout.widths, [key]: Math.max(min, Math.min(max, Math.round(size))) } })
          return <th scope="col" key={key} aria-label={label} style={{ width: width ? `calc((100cqi - ${reserved}px) * ${width / available})` : undefined }} aria-sort={current && !props.partial ? sort.descending ? "descending" : "ascending" : undefined}>
            {column.sortable === false ? label : <button type="button" onClick={event => {
              const table = event.currentTarget.closest("table")!
              if (table.getBoundingClientRect().top < 0) table.scrollIntoView()
              setSort({ key, descending: current && !sort.descending })
            }}>
              {label}{current && (sort.descending ? <ArrowDown size={14} /> : <ArrowUp size={14} />)}
            </button>}
            {visible.length > 1 && <span role="separator" aria-label={`Resize ${label}`} aria-orientation="vertical" tabIndex={0}
              aria-valuenow={widths[key] ?? Math.max(min, Math.min(max, width))} aria-valuemin={min} aria-valuemax={max}
              onDoubleClick={() => {
                const kept = { ...layout.widths }
                delete kept[key]
                apply({ ...layout, widths: kept })
              }}
              onKeyDown={event => {
                if (event.key !== "ArrowLeft" && event.key !== "ArrowRight") return
                event.preventDefault()
                resize((widths[key] ?? width) + (event.key === "ArrowLeft" ? -12 : 12))
              }}
              onPointerDown={event => {
                const handle = event.currentTarget
                const start = event.clientX
                handle.setPointerCapture(event.pointerId)
                handle.onpointermove = move => resize(width + move.clientX - start)
                handle.onlostpointercapture = () => { handle.onpointermove = null }
              }} />}
          </th>
        })}
        <th><span className="sr-only">Details</span></th>
      </tr></thead>
      <InventoryBody bounded={results.length > 3 * pageSize} rows={shown} height={layout.height} span={visible.length + (selectable ? 2 : 1)}>{(row, index) => {
        const name = columns[0].text(row) || "—"
        const identity = props.identity(row)
        return <tr key={row.id} aria-rowindex={index + 2} data-selected={selected.has(row.id)} onClick={event => {
          if ((event.target as Element).closest("a,button,input,label,select,textarea,td[data-selection]") || window.getSelection()?.toString()) return
          event.currentTarget.querySelector<HTMLButtonElement>("[aria-haspopup=dialog]")?.focus({ preventScroll: true })
          setActive(row.id)
        }}>
          {selectable && <td data-selection><label><input type="checkbox" aria-label={`Select ${identity.copy === "" ? row.id : name}`} checked={selected.has(row.id)} onChange={event => select([row], event.target.checked)} /></label></td>}
          <td>
            <div className={styles.identity}>
              {identity.icon}
              <button type="button" aria-haspopup="dialog" onKeyDown={event => {
                if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return
                const next = index + (event.key === "ArrowDown" ? 1 : -1)
                const target = surface.current?.querySelector<HTMLButtonElement>(`tbody tr[aria-rowindex="${next + 2}"] [aria-haspopup=dialog]`)
                if (target) {
                  event.preventDefault()
                  target.focus()
                  target.scrollIntoView({ block: "nearest" })
                }
              }} onClick={event => {
                if (event.detail && window.getSelection()?.toString()) return
                // Safari gives a button no focus on click, and the drawer returns focus to what had it.
                event.currentTarget.focus({ preventScroll: true })
                setActive(row.id)
              }}>
                <Match text={name} query={search} /><small>{identity.secondary}</small>
              </button>
              {identity.copy && <CopyValue label={identity.copy} value={identity.copy} />}
            </div>
            {folded.map(column => <div className={styles.folded} key={column.key}><span>{column.label} · </span>{cell(column, row, index + 2)}</div>)}
          </td>
          {visible.slice(1).map(({ column }) => <td key={column.key}>{cell(column, row, index + 2)}</td>)}
          <td><ChevronRight size={16} /></td>
        </tr>
      }}</InventoryBody>
    </table>}
    {space > 0 && !shown.length && !server?.loading && !server?.failure && props.empty}
    {server?.failure && <div role="alert">{server.message || `Could not load ${noun}.`} <Button variant="outline" disabled={server.waiting} onClick={() =>
      retry(`tbody tr[aria-rowindex="${shown.length + 2}"] [aria-haspopup=dialog]`)
    }>{server.waiting ? server.label : "Retry page"}</Button></div>}
    <div ref={end} tabIndex={-1} role="status" hidden={!space}>
      {server && !only ? <>
        {props.total != null && <>{shown.length} of {props.total} {noun} loaded. </>}
        {server.loading ? `Loading ${noun}...` : !server.failure && !server.nextCursor ? "End of results." : null}
      </> : <>{shown.length} of {only ? results.length : props.total ?? results.length} {noun}</>}
    </div>
    {editing && <Editor columns={columns} defaults={defaults} layout={layout} apply={apply} close={() => setEditing(false)} />}
    {item && <Drawer busy={props.detailBusy} title={columns[0].text(item) || "Details"} close={dismiss} footer={<>
      <Button variant="outline" disabled={props.detailBusy} onClick={dismiss}>Close</Button>{props.actions?.(item, close, position(item))}
    </>}>{props.details(item, close)}</Drawer>}
  </div>
}
