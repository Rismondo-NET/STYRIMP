// Dialogs and drawers return the focus to what opened them. Safari gives a clicked button no focus,
// so the focused element alone is not enough: the element the person pressed counts as well.
let pressed: { element: WeakRef<HTMLElement>; at: number } | undefined

if (typeof document !== "undefined") {
  document.addEventListener("pointerdown", event => {
    const target = event.target instanceof Element
      ? event.target.closest<HTMLElement>("button, a[href], summary, input, select, textarea, [role=button], [tabindex]") : null
    pressed = target ? { element: new WeakRef(target), at: Date.now() } : undefined
  }, true)
  // A key press made the keyboard the way of working. The focused element is the opener then.
  document.addEventListener("keydown", () => { pressed = undefined }, true)
}

/** Call before an overlay opens. An old press did not open it. */
export function rememberOpener(): HTMLElement | null {
  const active = document.activeElement
  if (active instanceof HTMLElement && active !== document.body && active !== document.documentElement) return active
  const clicked = pressed && Date.now() - pressed.at < 5000 ? pressed.element.deref() : undefined
  return clicked?.isConnected ? clicked : null
}

/**
 * Call when the overlay has closed. Focus that is already somewhere else stays there, for example in a menu
 * opened meanwhile. The fallback is used when the opener is gone or disabled.
 */
export function returnFocus(opener: HTMLElement | null, fallback?: HTMLElement | null) {
  const target = opener?.isConnected && !opener.matches(":disabled") ? opener : fallback
  const active = document.activeElement
  // The page, or a drawer around the opener, only holds the focus. A field of the closed overlay is no longer drawn.
  if (!target || (active && !active.contains(target) && active.getClientRects().length > 0)) return
  target.focus({ preventScroll: true })
}
