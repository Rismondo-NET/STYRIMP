"use client"

import { useEffect, useRef, useState, useSyncExternalStore, type ReactNode } from "react"
import { Menu, PanelLeftClose, PanelLeftOpen, X } from "lucide-react"

// The start script in the layout applies the stored choice before the first paint.
const storageKey = "styrimp-nav"
const isRail = () => document.documentElement.dataset.nav === "rail"

function subscribe(listener: () => void) {
  function onStorage(event: StorageEvent) {
    if (event.key !== storageKey && event.key !== null) return
    if (event.newValue === "rail") document.documentElement.dataset.nav = "rail"
    else delete document.documentElement.dataset.nav
    listener()
  }
  window.addEventListener("storage", onStorage)
  window.addEventListener(storageKey, listener)
  return () => {
    window.removeEventListener("storage", onStorage)
    window.removeEventListener(storageKey, listener)
  }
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
  function closeMenu() {
    setOpen(false)
    toggle.current?.focus()
  }

  useEffect(() => {
    if (!open) return
    const phone = window.matchMedia("(max-width: 700px)")
    function onKeyDown(event: KeyboardEvent) {
      if (event.key !== "Escape" || event.defaultPrevented) return
      // The browser closes an open popover or dialog itself. The menu below stays for the next Escape.
      if (document.querySelector(":popover-open, dialog[open]")) return
      closeMenu()
    }
    function onResize() {
      if (phone.matches) return
      setOpen(false)
      // The toggle is now hidden. Keep focus in the visible navigation.
      const sidebar = toggle.current?.closest("aside")
      const target = sidebar?.querySelector<HTMLElement>('[aria-current="page"]') ?? sidebar?.querySelector("a")
      target?.focus()
    }
    window.addEventListener("keydown", onKeyDown)
    phone.addEventListener("change", onResize)
    return () => {
      window.removeEventListener("keydown", onKeyDown)
      phone.removeEventListener("change", onResize)
    }
  }, [open])

  return <aside className="portal-sidebar" data-open={open || undefined} onClick={event => {
    if (open && event.target instanceof Element && event.target.closest("a")) closeMenu()
  }}>
    <div className="portal-brand">{brand}</div>
    <button ref={toggle} type="button" className="portal-menu-toggle" aria-expanded={open} aria-controls="portal-menu" aria-label={open ? "Close menu" : "Open menu"} onClick={() => open ? closeMenu() : setOpen(true)}>
      {open ? <X aria-hidden="true" /> : <Menu aria-hidden="true" />}
    </button>
    <div id="portal-menu" className="portal-menu">{children}<CollapseButton />{footer}</div>
  </aside>
}
