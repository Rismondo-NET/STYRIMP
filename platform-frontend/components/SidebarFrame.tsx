"use client"

import { useRef, useState, useSyncExternalStore, type ReactNode } from "react"
import { Menu, PanelLeftClose, PanelLeftOpen, X } from "lucide-react"

// The start script in the layout applies the stored choice before the first paint.
const storageKey = "styrimp-nav"
const isRail = () => document.documentElement.dataset.nav === "rail"

function subscribe(listener: () => void) {
  window.addEventListener(storageKey, listener)
  return () => window.removeEventListener(storageKey, listener)
}

function CollapseButton() {
  const rail = useSyncExternalStore(subscribe, isRail, () => false)
  const Icon = rail ? PanelLeftOpen : PanelLeftClose
  return <button type="button" className="portal-nav-link portal-collapse" aria-expanded={!rail} aria-controls="portal-menu" aria-label={rail ? "Expand menu" : "Collapse menu"} onClick={() => {
    if (rail) delete document.documentElement.dataset.nav
    else document.documentElement.dataset.nav = "rail"
    // Without storage the choice lasts until the page is left.
    try { if (rail) localStorage.removeItem(storageKey); else localStorage.setItem(storageKey, "rail") } catch {}
    window.dispatchEvent(new Event(storageKey))
  }}><Icon aria-hidden="true" /><span>{rail ? "Expand" : "Collapse menu"}</span></button>
}

/** On a phone the sidebar is one short bar, and the menu opens below it. */
export default function SidebarFrame({ brand, footer, children }: { brand: ReactNode; footer: ReactNode; children: ReactNode }) {
  const toggle = useRef<HTMLButtonElement>(null)
  const [open, setOpen] = useState(false)
  return <aside className="portal-sidebar" data-open={open || undefined} onKeyDown={event => {
    if (event.key === "Escape" && open) {
      setOpen(false)
      toggle.current?.focus()
    }
  }}>
    <div className="portal-brand">{brand}</div>
    <button ref={toggle} type="button" className="portal-menu-toggle" aria-expanded={open} aria-controls="portal-menu" aria-label={open ? "Close menu" : "Open menu"} onClick={() => setOpen(!open)}>
      {open ? <X aria-hidden="true" /> : <Menu aria-hidden="true" />}
    </button>
    <div id="portal-menu" className="portal-menu">{children}<CollapseButton />{footer}</div>
  </aside>
}
