"use client"

import { useEffect, useId, useRef, useState, type KeyboardEvent } from "react"
import { Building2, Check, ChevronDown, Search, X } from "lucide-react"
import { Match } from "@/components/ui/search"
import { Badge } from "@/components/ui/badge"
import { customerSearchEnabled, type SwitcherCustomer } from "@/lib/customer-switcher"
import { useCustomerPicker } from "./useCustomerPicker"

type Props = {
  preview: boolean
  customers: readonly SwitcherCustomer[]
  customerId: string | null
  onSelect: (customerId: string) => void
  disabled?: boolean
  /** Offers all customers at once, on pages that can list them together. */
  onSelectAll?: () => void
  /** The requested customer is not there, so nothing is chosen. */
  unavailable?: boolean
}

export default function CustomerSwitcher({ customers, preview, customerId, onSelect, disabled = false, onSelectAll, unavailable }: Props) {
  const [open, setOpen] = useState(false)
  const [search, setSearch] = useState("")
  const [focusedId, setFocusedId] = useState<string | null>(customerId)
  const rootRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const menuRef = useRef<HTMLDivElement>(null)
  const searchRef = useRef<HTMLInputElement>(null)
  const menuId = useId()
  const customer = customers.find((item) => item.id === customerId)
  const everyone = Boolean(onSelectAll) && !customerId && !unavailable
  const name = customer?.name || (everyone ? "All customers" : "Choose customer")
  const picker = useCustomerPicker(open, search, preview ? customers : undefined)
  const visibleCustomers = picker.items
  // The field is there unless the list is known to be short. It then stays while the menu is open, so it never takes the focus away.
  const [searchable, setSearchable] = useState(false)
  if (open && !searchable && customerSearchEnabled(picker.total)) setSearchable(true)
  const ready = visibleCustomers.length > 0 || !!picker.failure
  const tabStopId = visibleCustomers.some((item) => item.id === focusedId) ? focusedId : visibleCustomers[0]?.id

  useEffect(() => {
    if (!open) return
    function positionMenu() {
      const root = rootRef.current
      const menu = menuRef.current
      if (!root || !menu) return
      const bounds = root.getBoundingClientRect()
      const below = window.innerHeight - bounds.bottom - 16
      const above = bounds.top - 16
      const list = menu.querySelector<HTMLElement>("[role=listbox]")
      const searchRow = menu.querySelector<HTMLElement>(".customer-switcher-search")
      const desiredHeight = Math.min(420, window.innerHeight * .55, list?.scrollHeight || 0) + (searchRow?.offsetHeight || 0) + 14
      const side = below < desiredHeight && above > below ? "above" : "below"
      menu.dataset.side = side
      menu.style.setProperty("--customer-switcher-space", `${Math.max(0, side === "above" ? above : below)}px`)
    }
    positionMenu()
    if (!rootRef.current?.contains(document.activeElement) || document.activeElement === triggerRef.current) {
      const first = menuRef.current?.querySelector<HTMLButtonElement>('[role="option"][tabindex="0"], button[data-retry]')
      if (searchRef.current || ready) (searchRef.current ?? first)?.focus()
    }
    function closeOutside(event: PointerEvent) {
      if (!rootRef.current?.contains(event.target as Node)) setOpen(false)
    }
    document.addEventListener("pointerdown", closeOutside)
    window.addEventListener("resize", positionMenu)
    window.addEventListener("scroll", positionMenu, true)
    return () => {
      document.removeEventListener("pointerdown", closeOutside)
      window.removeEventListener("resize", positionMenu)
      window.removeEventListener("scroll", positionMenu, true)
    }
  }, [open, ready, searchable])

  function openMenu() {
    setSearchable(false)
    setSearch("")
    setFocusedId(customerId)
    setOpen(true)
  }

  function closeMenu() {
    setOpen(false)
    triggerRef.current?.focus()
  }

  function choose(select: () => void) {
    closeMenu()
    select()
    // Licenses remounts its workbench when the customer changes.
    requestAnimationFrame(() => {
      const trigger = document.querySelector<HTMLButtonElement>("[data-customer-switcher-trigger]")
      if (trigger?.getAttribute("aria-expanded") === "false") trigger.focus()
    })
  }

  function handleMenuKeyDown(event: KeyboardEvent<HTMLDivElement>) {
    if (event.key === "Escape") {
      event.preventDefault()
      event.stopPropagation()
      closeMenu()
      return
    }
    const options = Array.from(menuRef.current?.querySelectorAll<HTMLButtonElement>('[role="option"]') || [])
    const fromSearch = event.target === searchRef.current
    if (event.key === "Enter" && fromSearch && visibleCustomers[0]) {
      event.preventDefault()
      choose(() => onSelect(visibleCustomers[0].id))
      return
    }
    if (!options.length) return
    const index = options.indexOf(document.activeElement as HTMLButtonElement)
    let nextIndex: number
    if (event.key === "ArrowDown") nextIndex = (index + 1) % options.length
    else if (event.key === "ArrowUp") nextIndex = index < 0 ? options.length - 1 : (index - 1 + options.length) % options.length
    else if (event.key === "Home" && !fromSearch) nextIndex = 0
    else if (event.key === "End" && !fromSearch) nextIndex = options.length - 1
    else return
    event.preventDefault()
    options[nextIndex].focus()
    options[nextIndex].scrollIntoView({ block: "nearest" })
  }

  return <div className="customer-switcher" ref={rootRef} onBlur={(event) => {
    if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setOpen(false)
  }}>
    <button type="button" className="customer-switcher-trigger" data-customer-switcher-trigger ref={triggerRef}
      aria-label={name === "Choose customer" ? name : `Change customer, ${name}`} aria-haspopup="dialog" aria-expanded={open} aria-controls={open ? menuId : undefined}
      disabled={disabled} onClick={() => open ? closeMenu() : openMenu()}
      onKeyDown={(event) => {
        if (event.key === "ArrowDown" || event.key === "ArrowUp") { event.preventDefault(); openMenu() }
      }}>
      <span className="customer-switcher-name">{name}</span>
      <ChevronDown className="customer-switcher-chevron" size={16} aria-hidden="true" />
    </button>
    {open ? <div id={menuId} className="customer-switcher-popover" role="dialog" aria-label="Choose customer" ref={menuRef} onKeyDown={handleMenuKeyDown}>
      {searchable ? <div className="customer-switcher-search">
        <Search size={16} aria-hidden="true" />
        <input className="ui-input" ref={searchRef} type="search" aria-label="Search customers" placeholder="Search name or tenant ID" value={search}
          onChange={(event) => { setSearch(event.target.value); setFocusedId(null) }} />
        {search ? <button className="search-clear" type="button" aria-label="Clear search" onClick={() => { setSearch(""); searchRef.current?.focus() }}><X size={16} aria-hidden="true" /></button> : null}
      </div> : null}
      <div className="customer-switcher-options" onScroll={picker.scroll} role="listbox" aria-label="Customers">
        {onSelectAll && !search ? <button type="button" className="customer-switcher-option" role="option" aria-selected={everyone}
          tabIndex={customerId ? -1 : 0} onFocus={() => setFocusedId(null)} onClick={() => choose(onSelectAll)}>
          <span className="autopilot-context-avatar" aria-hidden="true"><Building2 size={18} /></span>
          <span className="customer-switcher-option-identity"><strong>All customers</strong></span>
          {everyone ? <Check size={16} aria-hidden="true" /> : null}
        </button> : null}
        {visibleCustomers.map((item) => <button type="button" className="customer-switcher-option" key={item.id} role="option"
          aria-selected={item.id === customerId} tabIndex={item.id === tabStopId && !(onSelectAll && !customerId && !search) ? 0 : -1} onFocus={() => setFocusedId(item.id)} onClick={() => choose(() => onSelect(item.id))}>
          <span className="autopilot-context-avatar" aria-hidden="true"><Building2 size={18} /></span>
          <span className="customer-switcher-option-identity">
            <strong><Match text={item.name} query={search} /></strong>
            <span className="autopilot-context-caption detail-mono" title={item.tenantId}><Match text={item.tenantId} query={search} /></span>
          </span>
          {item.status.toLowerCase() !== "active" ? <Badge variant={item.status.toLowerCase() === "suspended" ? "pending" : "neutral"}>{item.status.replaceAll("_", " ")}</Badge> : null}
          {item.id === customerId ? <Check size={16} aria-hidden="true" /> : null}
        </button>)}
      </div>
      {picker.failure ? <p role="alert">Could not load customers. <button data-retry type="button" onClick={picker.retry}>Retry loading</button></p>
        : picker.loading ? <p className="customer-switcher-empty" role="status">Loading customers...</p>
        : visibleCustomers.length === 0 ? <p className="customer-switcher-empty" role="status">No customers match your search. Try another name or tenant ID.</p> : null}
    </div> : null}
  </div>
}
