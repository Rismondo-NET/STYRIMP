"use client"

import { useLayoutEffect, useRef, useState, useSyncExternalStore, type ReactNode } from "react"
import { useBackdropDismiss } from "@/components/ui/useBackdropDismiss"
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

/** On a phone the sidebar is one short bar, with a modal menu. */
export default function SidebarFrame({ brand, footer, children }: { brand: ReactNode; footer: ReactNode; children: ReactNode }) {
  const toggle = useRef<HTMLButtonElement>(null)
  const [open, setOpen] = useState(false)
  const drawer = useRef<HTMLDialogElement>(null)
  function closeMenu() {
    drawer.current?.close()
    setOpen(false)
    toggle.current?.focus({ preventScroll: true })
  }

  const { props: dismiss } = useBackdropDismiss({ close: closeMenu })

  useLayoutEffect(() => {
    if (!open) return
    const dialog = drawer.current!
    dialog.showModal()
    const phone = window.matchMedia("(max-width: 700px)")
    function onResize() {
      if (phone.matches) return
      setOpen(false)
      requestAnimationFrame(() => {
        const sidebar = toggle.current?.closest("aside")
        const target = sidebar?.querySelector<HTMLElement>('[aria-current="page"]') ?? sidebar?.querySelector("a")
        target?.focus()
      })
    }
    phone.addEventListener("change", onResize)
    return () => {
      phone.removeEventListener("change", onResize)
      dialog.close()
    }
  }, [open])

  const menu = <div id="portal-menu" className="portal-menu">{children}<CollapseButton />{footer}</div>
  return <aside className="portal-sidebar">
    <div className="portal-brand">{brand}</div>
    <button ref={toggle} type="button" className="portal-menu-toggle" aria-expanded={open} aria-controls="portal-menu" aria-haspopup="dialog" aria-label="Open menu" onClick={() => setOpen(true)}>
      <Menu aria-hidden="true" />
    </button>
    {open ? <dialog ref={drawer} className="portal-drawer" aria-label="Navigation" onCancel={event => {
      event.preventDefault()
      closeMenu()
    }} {...dismiss} onClick={event => {
      if (event.target instanceof Element && event.target.closest("a")) closeMenu()
      else dismiss.onClick(event)
    }}>
      <div className="portal-drawer-header">
        <div className="portal-brand">{brand}</div>
        <button type="button" className="portal-menu-toggle" aria-label="Close menu" onClick={closeMenu}><X aria-hidden="true" /></button>
      </div>
      {menu}
    </dialog> : menu}
  </aside>
}
