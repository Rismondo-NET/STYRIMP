import assert from "node:assert/strict"
import test from "node:test"
import { endsPress, movePress, outside, readGuard, startPress, tapSlop } from "./backdrop-dismiss.ts"

// A drawer on the right of a 1000 x 800 window, 460 px wide.
const panel = { left: 540, top: 0, right: 1000, bottom: 800 }
const mouse = (x, y, extra = {}) => ({ button: 0, isPrimary: true, pointerId: 1, pointerType: "mouse", clientX: x, clientY: y, ...extra })
const touch = (x, y, extra = {}) => mouse(x, y, { pointerType: "touch", pointerId: 7, ...extra })
const click = (x, y, button = 0) => ({ button, clientX: x, clientY: y })

test("a press and a click on the backdrop dismiss", () => {
  const press = startPress(mouse(100, 100), panel, true)
  assert.ok(press)
  assert.equal(endsPress(press, click(120, 100), panel, true), true)
})

test("padding inside the panel box is inside", () => {
  assert.equal(outside(panel, 541, 1), false)
  assert.equal(outside(panel, 540, 0), false)
  assert.equal(outside(panel, 539, 1), true)
  assert.equal(startPress(mouse(545, 20), panel, true), null)
})

test("a press that begins inside never dismisses, wherever it ends", () => {
  // The click target is then the closest common ancestor, which is the backdrop itself.
  const press = startPress(mouse(700, 100), panel, true)
  assert.equal(press, null)
  assert.equal(endsPress(press, click(100, 100), panel, true), false)
})

test("a press on the backdrop released inside does nothing", () => {
  const press = startPress(mouse(100, 100), panel, true)
  assert.equal(endsPress(press, click(700, 100), panel, true), false)
})

test("only the primary button counts", () => {
  assert.equal(startPress(mouse(100, 100, { button: 2 }), panel, true), null)
  assert.equal(startPress(mouse(100, 100, { isPrimary: false }), panel, true), null)
  const press = startPress(mouse(100, 100), panel, true)
  assert.equal(endsPress(press, click(100, 100, 1), panel, true), false)
})

test("a click without a press never counts, like one made with the keyboard", () => {
  assert.equal(endsPress(null, click(0, 0), panel, true), false)
  assert.equal(endsPress(startPress(mouse(100, 100), panel, true), click(0, 0), panel, true), false)
})

test("a nested overlay or control is not the backdrop", () => {
  assert.equal(startPress(mouse(100, 100), panel, false), null)
  const press = startPress(mouse(100, 100), panel, true)
  assert.equal(endsPress(press, click(100, 100), panel, false), false)
})

test("a touch that moves is a scroll, not a tap", () => {
  const press = startPress(touch(100, 400), panel, true)
  assert.ok(movePress(press, { pointerId: 7, clientX: 100 + tapSlop, clientY: 400 }))
  assert.equal(movePress(press, { pointerId: 7, clientX: 100, clientY: 400 + tapSlop + 1 }), null)
  assert.equal(movePress(null, { pointerId: 7, clientX: 100, clientY: 400 }), null)
})

test("a mouse may move while it stays on the backdrop", () => {
  const press = startPress(mouse(100, 100), panel, true)
  assert.equal(movePress(press, { pointerId: 1, clientX: 300, clientY: 300 }), press)
})

test("another pointer does not disturb the press", () => {
  const press = startPress(touch(100, 400), panel, true)
  assert.equal(movePress(press, { pointerId: 9, clientX: 900, clientY: 900 }), press)
})

test("a part that reports a clean state overrides typing, so a finished save or a filter lets the overlay close", () => {
  const registry = new Map([[Symbol("a"), { dirty: false }]])
  assert.deepEqual(readGuard(registry, true), { busy: false, dirty: false })
  registry.set(Symbol("b"), { busy: true, dirty: true })
  assert.deepEqual(readGuard(registry, false), { busy: true, dirty: true })
})

test("without a report, typing or choosing decides", () => {
  assert.deepEqual(readGuard(new Map(), true), { busy: false, dirty: true })
  assert.deepEqual(readGuard(new Map([[Symbol("c"), { busy: false }]]), false), { busy: false, dirty: false })
})
