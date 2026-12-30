// One rule for every overlay: a click on the backdrop closes it only when the press
// and the click both land on the backdrop, with the primary button or a tap.

export type Box = { left: number; top: number; right: number; bottom: number }
export type PointerLike = { button: number; isPrimary: boolean; pointerId: number; pointerType: string; clientX: number; clientY: number }
export type ClickLike = { button: number; clientX: number; clientY: number }
export type Press = { id: number; type: string; x: number; y: number }
export type Decision = "close" | "keep" | "ignore"

/** A finger that moves further than this was scrolling or dragging, not tapping. */
export const tapSlop = 10

/** A point on the backdrop is outside the panel box. Padding inside the panel is inside. */
export function outside(box: Box, x: number, y: number) {
  return x < box.left || x > box.right || y < box.top || y > box.bottom
}

/** Starts tracking a press. Only a primary press that begins on the backdrop counts. */
export function startPress(event: PointerLike, box: Box, onBackdrop: boolean): Press | null {
  if (!onBackdrop || !event.isPrimary || event.button !== 0 || !outside(box, event.clientX, event.clientY)) return null
  return { id: event.pointerId, type: event.pointerType, x: event.clientX, y: event.clientY }
}

/** A touch that drifts is a scroll or a drag. A mouse may drift while it stays on the backdrop. */
export function movePress(press: Press | null, event: Pick<PointerLike, "pointerId" | "clientX" | "clientY">): Press | null {
  if (!press || press.id !== event.pointerId || press.type === "mouse") return press
  return Math.hypot(event.clientX - press.x, event.clientY - press.y) > tapSlop ? null : press
}

/**
 * Whether the click that follows ends a backdrop press. The target of a click is the closest common
 * ancestor of press and release, so a press inside the panel that is released outside also reports
 * the backdrop. The recorded press and the coordinates tell these apart. A click made with the
 * keyboard has no press and no position, and never counts.
 */
export function endsPress(press: Press | null, click: ClickLike, box: Box, onBackdrop: boolean) {
  if (!press || !onBackdrop || click.button !== 0) return false
  if (click.clientX === 0 && click.clientY === 0) return false
  return outside(box, click.clientX, click.clientY)
}

/** What one part of an overlay reports: work that is running, and whether closing would lose something. */
export type GuardState = { busy?: boolean; dirty?: boolean }
export type GuardRegistry = Map<symbol, GuardState>

/** Reads the registry the way a backdrop click does. A part that reports no `dirty` leaves it to the input events. */
export function readGuard(registry: GuardRegistry, touched: boolean) {
  const entries = [...registry.values()]
  const reported = entries.filter(entry => entry.dirty !== undefined)
  return {
    busy: entries.some(entry => entry.busy),
    dirty: reported.length ? reported.some(entry => entry.dirty) : touched,
  }
}
