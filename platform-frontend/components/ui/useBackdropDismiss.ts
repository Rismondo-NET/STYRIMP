"use client"

import { useCallback, useLayoutEffect, useRef, useState, type MouseEvent, type PointerEvent, type SyntheticEvent } from "react"
import { endsPress, readGuard, type GuardRegistry, movePress, startPress, type Box, type Decision, type Press } from "@/lib/backdrop-dismiss"

type Options = {
  /** Called by every route that dismisses, so a backdrop click takes the same path as Close. */
  close: () => void
  /** A running save must finish. Nothing happens. */
  busy?: boolean
  /** True or false decides. Left out, parts of the content report through OverlayGuard, or the hook watches for typing and choosing. */
  dirty?: boolean
  /** The element whose box is the panel. A native dialog is its own panel. */
  panel?: () => HTMLElement | null
  /** The element that reports a backdrop click. A native dialog reports itself; a plain backdrop does too. */
  backdrop?: () => HTMLElement | null
}

/** Typed or chosen input that would be lost. Search boxes only filter. */
function holdsInput(target: EventTarget | null) {
  if (!(target instanceof Element)) return false
  const field = target.closest("input, textarea, select")
  if (!field) return false
  if (field instanceof HTMLInputElement && field.type === "search") return false
  return field.getAttribute("role") !== "searchbox"
}

const rectangle = (element: Element): Box => element.getBoundingClientRect()

/**
 * Props for the overlay element that receives the backdrop clicks (the `<dialog>` or the backdrop div).
 * Changed input keeps the overlay open and moves the focus to the panel, busy work is left alone.
 */
export function useBackdropDismiss({ close, busy = false, dirty, panel, backdrop }: Options) {
  const [registry] = useState<GuardRegistry>(() => new Map())
  const press = useRef<Press | null>(null)
  const touched = useRef(false)
  const latest = useRef({ close, busy, dirty })
  useLayoutEffect(() => { latest.current = { close, busy, dirty } }, [close, busy, dirty])

  const decide = useCallback((): Decision => {
    const { busy: working, dirty: explicit } = latest.current
    const reported = readGuard(registry, touched.current)
    if (working || reported.busy) return "ignore"
    return (explicit || (explicit === undefined && reported.dirty)) ? "keep" : "close"
  }, [registry])

  // The overlay in this event, as opposed to one nested inside it.
  const own = (event: SyntheticEvent<HTMLElement>) => event.target === (backdrop?.() ?? event.currentTarget)
  const box = (event: SyntheticEvent<HTMLElement>) => rectangle((panel?.() ?? event.currentTarget))

  const props = {
    onPointerDown(event: PointerEvent<HTMLElement>) {
      // A second finger or button is never a tap.
      if (!event.isPrimary) { press.current = null; return }
      press.current = startPress(event, box(event), own(event))
    },
    onPointerMove(event: PointerEvent<HTMLElement>) {
      press.current = movePress(press.current, event)
    },
    onPointerCancel() { press.current = null },
    onInput(event: SyntheticEvent<HTMLElement>) {
      if (holdsInput(event.target)) touched.current = true
    },
    onClick(event: MouseEvent<HTMLElement>) {
      const started = press.current
      press.current = null
      if (!endsPress(started, event, box(event), own(event))) return
      // Nothing under the overlay and no outer overlay hears this click.
      event.stopPropagation()
      event.preventDefault()
      const decision = decide()
      if (decision === "close") latest.current.close()
      else if (decision === "keep") (panel?.() ?? event.currentTarget).focus({ preventScroll: true })
    },
  }
  return { props, registry }
}
