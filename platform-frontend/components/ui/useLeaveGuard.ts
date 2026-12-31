"use client"

import { useCallback, useLayoutEffect, useRef } from "react"
import { flushSync } from "react-dom"
import { watchLeave } from "@/lib/leave"

/**
 * close must drop the input, by unmounting the form or by returning it to the saved values. It must keep its identity.
 * Only an explicit discard runs the original navigation. When the sign-in ends the form stays, because the page then
 * asks the person to copy what they typed.
 */
export function useLeaveGuard(dirty: boolean, busy: boolean, close: () => void) {
  const dialog = useRef<HTMLDialogElement>(null)
  const pending = useRef<() => void>(undefined)
  // Weak, so that a field which has left the page is not kept in memory with what it held.
  const field = useRef<WeakRef<HTMLElement>>(undefined)

  useLayoutEffect(() => {
    if (!dirty && !busy) return
    return watchLeave(proceed => {
      // One question at a time. A navigation asked for while another one is open goes nowhere.
      if (busy || pending.current || !dialog.current || document.querySelector('dialog[role="alertdialog"][open]')) return
      pending.current = proceed
      dialog.current.showModal()
    })
  }, [dirty, busy])

  const dismiss = useCallback(() => {
    pending.current = undefined
    dialog.current?.close()
  }, [])

  useLayoutEffect(() => {
    // A form that stays on the page must not keep the question open.
    const clear = () => {
      dismiss()
      flushSync(close)
    }
    window.addEventListener("styrimp:signing-out", clear)
    window.addEventListener("pagehide", clear)
    return () => {
      pending.current = undefined
      window.removeEventListener("styrimp:signing-out", clear)
      window.removeEventListener("pagehide", clear)
    }
  }, [close, dismiss])

  function rememberField(target: HTMLElement) {
    if (target.matches("input, textarea, select")) field.current = new WeakRef(target)
  }

  function keep() {
    dismiss()
    const target = field.current?.deref()
    // An open dialog keeps the focus. The field behind it cannot be used.
    const over = document.querySelector<HTMLElement>('[role="dialog"][aria-modal="true"]')
    if (!over || over.contains(target ?? null)) target?.focus()
    else if (!over.contains(document.activeElement)) over.focus()
  }

  function discard() {
    const proceed = pending.current
    if (!proceed || busy) return
    // The next page can be this one again, for example with another customer.
    dismiss()
    // Remove beforeunload before following a full-page link, even when both happen in one click.
    flushSync(close)
    if (proceed !== close) proceed()
  }

  return { dialog, rememberField, keep, discard }
}
