"use client"

import { useLayoutEffect, useRef } from "react"
import { flushSync } from "react-dom"
import { watchLeave } from "@/lib/leave"

/** close must unmount the form. Only an explicit discard runs the original navigation. */
export function useLeaveGuard(dirty: boolean, busy: boolean, close: () => void) {
  const dialog = useRef<HTMLDialogElement>(null)
  const pending = useRef<() => void>(undefined)
  const field = useRef<HTMLElement>(null)

  useLayoutEffect(() => {
    if (!dirty && !busy) return
    return watchLeave(proceed => {
      if (busy || pending.current || !dialog.current) return
      pending.current = proceed
      dialog.current.showModal()
    })
  }, [dirty, busy])

  useLayoutEffect(() => {
    const clear = () => flushSync(close)
    window.addEventListener("styrimp:signing-out", clear)
    window.addEventListener("styrimp:sign-in-ended", clear)
    window.addEventListener("pagehide", clear)
    return () => {
      pending.current = undefined
      window.removeEventListener("styrimp:signing-out", clear)
      window.removeEventListener("styrimp:sign-in-ended", clear)
      window.removeEventListener("pagehide", clear)
    }
  }, [close])

  function rememberField(target: HTMLElement) {
    if (target.matches("input, textarea, select")) field.current = target
  }

  function keep() {
    pending.current = undefined
    dialog.current?.close()
    field.current?.focus()
  }

  function discard() {
    const proceed = pending.current
    if (!proceed || busy) return
    // Remove beforeunload before following a full-page link, even when both happen in one click.
    flushSync(close)
    if (proceed !== close) proceed()
  }

  return { dialog, rememberField, keep, discard }
}
