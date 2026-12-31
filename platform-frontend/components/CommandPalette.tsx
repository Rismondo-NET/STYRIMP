"use client"

import { useCallback, useEffect, useId, useRef, useState, type KeyboardEvent } from "react"
import { useRouter } from "next/navigation"
import { useBackdropDismiss } from "@/components/ui/useBackdropDismiss"
import { Match } from "@/components/ui/search"
import { Search, X } from "lucide-react"
import { requestLeave } from "@/lib/leave"
import { useAnyBusy } from "@/lib/busy"
import { commandIcons } from "@/components/nav-icons"
import { rememberOpener, returnFocus } from "@/lib/opener"
import { useCustomerPicker } from "./useCustomerPicker"
import { buildLinks, COMMAND_GROUPS, filterCommands, withoutDeviceChanges, type Command } from "@/lib/navigation"
import type { AutopilotCapabilitiesResponse } from "@/types/autopilot"

export default function CommandPalette({ commands, deviceCapabilitiesPath, preview = false, searchCustomers }: { searchCustomers?: boolean; commands: Command[]; deviceCapabilitiesPath?: string; preview?: boolean }) {
  const router = useRouter()
  // A command can lead to another customer. That waits until the page has saved.
  const busy = useAnyBusy()
  const dialogRef = useRef<HTMLDialogElement>(null)
  // The search text only filters, so nothing is lost when the palette closes.
  const { props: dismiss } = useBackdropDismiss({ close: () => dialogRef.current?.close(), dirty: false })
  const input = useRef<HTMLInputElement>(null)
  const list = useRef<HTMLUListElement>(null)
  const listId = useId()
  const [query, setQuery] = useState("")
  const [active, setActive] = useState(0)
  // The path that allowed device changes, so an answer never counts for another customer.
  const [allowedPath, setAllowedPath] = useState<string>()
  const deviceChanges = preview || (deviceCapabilitiesPath !== undefined && allowedPath === deviceCapabilitiesPath)
  const [opened, setOpened] = useState(false)
  const opener = useRef<HTMLElement | null>(null)
  const fallback = useRef<HTMLElement | null>(null)
  const picker = useCustomerPicker(opened && !!searchCustomers, query, undefined, "commands")
  const choices: Command[] = searchCustomers ? picker.items.map(item => ({
    label: item.name, hint: "Customer", icon: "customer", href: buildLinks({ variant: "admin", roles: [], customerId: item.id }).overview,
  })) : []
  const results = filterCommands([...(deviceChanges ? commands : withoutDeviceChanges(commands)), ...choices], query)

  const awaiting = !!searchCustomers && picker.loading
  const updateQuery = useCallback((value: string) => {
    setQuery(value)
    setActive(0)
    list.current?.scrollTo(0, 0)
  }, [])

  const open = useCallback(() => {
    updateQuery("")
    opener.current = rememberOpener()
    // The customer menu closes when it loses the focus, and its search field goes with it.
    fallback.current = opener.current?.closest(".customer-switcher")?.querySelector<HTMLElement>("[data-customer-switcher-trigger]") ?? null
    setOpened(true)
    dialogRef.current?.showModal()
    input.current?.focus()
  }, [updateQuery])

  const asks = !preview && commands.some((command) => command.changesDevices)
  useEffect(() => {
    if (!asks || !deviceCapabilitiesPath) return
    const controller = new AbortController()
    // Offered only after the server has confirmed it; a failure leaves it out.
    void fetch(deviceCapabilitiesPath, { cache: "no-store", signal: controller.signal })
      .then((response) => response.ok ? response.json() as Promise<AutopilotCapabilitiesResponse> : null)
      .then((capabilities) => { if (capabilities?.canUploadToExistingDeviceGroup) setAllowedPath(deviceCapabilitiesPath) })
      .catch(() => undefined)
    return () => controller.abort()
  }, [asks, deviceCapabilitiesPath])

  useEffect(() => {
    function onKeyDown(event: globalThis.KeyboardEvent) {
      if (!(event.ctrlKey || event.metaKey) || event.altKey || event.shiftKey || event.key.toLowerCase() !== "k") return
      event.preventDefault()
      // Another dialog can hold unsaved input. Native ones carry no aria-modal attribute.
      if (busy || document.querySelector('dialog:modal, [aria-modal="true"]:not(:has([data-allow-commands]))')) return
      open()
    }
    document.addEventListener("keydown", onKeyDown)
    return () => document.removeEventListener("keydown", onKeyDown)
  }, [open, busy])

  function run(command: Command) {
    if (busy) return
    dialogRef.current?.close()
    requestLeave(() => router.push(command.href))
  }

  function onInputKeyDown(event: KeyboardEvent<HTMLInputElement>) {
    if (event.nativeEvent.isComposing) return
    if (event.key === "ArrowDown" || event.key === "ArrowUp") {
      event.preventDefault()
      if (!results.length) return
      const next = (active + (event.key === "ArrowDown" ? 1 : results.length - 1)) % results.length
      setActive(next)
      document.getElementById(`${listId}-${next}`)?.scrollIntoView({ block: "nearest" })
    } else if (event.key === "Enter") {
      event.preventDefault()
      // The list may still be about an earlier text. Enter does nothing until the customers of this one are there.
      if (results[active] && !awaiting) run(results[active])
    }
  }

  return <>
    <button type="button" className="command-trigger" aria-haspopup="dialog" aria-keyshortcuts="Control+k Meta+k" disabled={busy} onClick={open}>
      <Search aria-hidden="true" /><span className="command-trigger-label">Search or run an action</span><kbd>Ctrl K</kbd>
    </button>
    <dialog ref={dialogRef} onClose={event => {
      // The browser reports a close late. The search may be open again by then.
      if (event.currentTarget.open) return
      setOpened(false)
      returnFocus(opener.current, fallback.current)
    }} className="command-dialog" aria-label="Search or run an action" {...dismiss}>
      <div>
        <div className="command-search">
          <Search aria-hidden="true" />
          <input ref={input} type="text" autoFocus role="combobox" aria-label="Search or run an action" aria-expanded="true" aria-autocomplete="list" aria-controls={listId}
            aria-activedescendant={results[active] ? `${listId}-${active}` : undefined} autoComplete="off" spellCheck={false} placeholder="Search or run an action"
            value={query} onChange={(event) => updateQuery(event.target.value)} onKeyDown={onInputKeyDown} />
          {query ? <button className="command-clear" type="button" onClick={() => { updateQuery(""); input.current?.focus() }}>Clear</button> : null}
          <button type="button" className="command-dismiss" aria-label="Close search" onClick={() => dialogRef.current?.close()}><X aria-hidden="true" size={18} /></button>
        </div>
        <ul onScroll={picker.scroll} ref={list} id={listId} className="command-results" role="listbox" aria-label="Results">
          {(query.trim() ? [{ hint: null, label: "Results" }] : COMMAND_GROUPS).map(({ hint, label }) => {
            const start = hint ? results.findIndex(command => command.hint === hint) : 0
            if (start < 0 || !results.length) return null
            const matches = hint ? results.filter(command => command.hint === hint) : results
            return <li key={label} role="group" aria-label={label}>
              <div className="command-heading" aria-hidden="true">{label} <span>{matches.length}</span></div>
              {matches.map((command, offset) => {
                const index = start + offset
                const Icon = commandIcons[command.icon]
                return <div key={command.hint + command.href} id={`${listId}-${index}`} role="option" aria-selected={index === active}
                  className="command-result" onPointerMove={() => setActive(index)} onClick={() => run(command)}>
                  <Icon aria-hidden="true" />
                  <span className="command-result-label"><Match text={command.label} query={query} /></span>
                  {command.description ? <span className="command-result-description"><Match text={command.description} query={query} /></span> : null}
                </div>
              })}
            </li>
          })}
        </ul>
        <span className="sr-only" role="status">{results.length ? `${results.length} results` : ""}</span>
        {searchCustomers && picker.failure ? <p role="alert">Could not load customers. <button onClick={picker.retry}>Retry loading</button></p>
          : searchCustomers && picker.loading ? <p role="status">Loading customers...</p>
          : results.length ? null : <p className="command-empty" role="status">Nothing matches “{query}”. Try the name of a page or an action.</p>}
        <p className="command-keys" aria-hidden="true"><span><kbd>↑</kbd><kbd>↓</kbd> choose</span><span><kbd>Enter</kbd> open</span><span><kbd>Esc</kbd> close</span></p>
      </div>
    </dialog>
  </>
}
