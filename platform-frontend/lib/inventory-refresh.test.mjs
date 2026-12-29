import test from "node:test"
import assert from "node:assert/strict"
import { setImmediate } from "node:timers/promises"
import { observeInventory, refreshWindow } from "./inventory-refresh.ts"

function browser(t) {
  t.mock.timers.enable({ apis: ["Date"], now: Date.parse("2026-12-29T10:00:00Z") })
  globalThis.window = Object.assign(new EventTarget(), { location: { pathname: "/dashboard" } })
  globalThis.document = Object.assign(new EventTarget(), { hidden: false })
  t.after(() => { delete globalThis.window; delete globalThis.document })
  return minutes => {
    t.mock.timers.tick(minutes * 60_000)
    window.dispatchEvent(new Event("focus"))
  }
}

for (const [area, minutes] of [["licenses", 5], ["devices", 15]]) {
  test(`${area} handles Strict Mode cleanup, focus and tab visibility once per limit`, async t => {
    const focus = browser(t)
    const check = refreshWindow()
    const read = t.mock.fn(async () => ({ outcome: "synced" }))
    const reload = t.mock.fn()
    const mount = () => observeInventory(check, area, null, read, () => {}, reload)
    mount()()
    const stop = mount()
    focus(0)
    await setImmediate()
    assert.equal(read.mock.callCount(), 1)
    assert.equal(reload.mock.callCount(), 1)
    focus(minutes - 1)
    document.hidden = true
    focus(1)
    assert.equal(read.mock.callCount(), 1)
    document.hidden = false
    document.dispatchEvent(new Event("visibilitychange"))
    focus(0)
    assert.equal(read.mock.callCount(), 2)
    stop()
    await setImmediate()
    assert.equal(reload.mock.callCount(), 1)
  })
}

test("fresh data, failures, retryAt and previews", async t => {
  const focus = browser(t)
  const read = t.mock.fn(async () => ({ outcome: "failed", retryAt: new Date(Date.now() + 600_000).toISOString() }))
  const states = []
  const mount = () => observeInventory(refreshWindow(), "licenses", new Date().toISOString(), read, state => states.push(state), assert.fail)
  const stop = mount()
  focus(4)
  assert.equal(read.mock.callCount(), 0)
  focus(1)
  await setImmediate()
  assert.deepEqual(states.slice(-2), ["updating", "failed"])
  focus(9)
  assert.equal(read.mock.callCount(), 1)
  focus(1)
  assert.equal(read.mock.callCount(), 2)
  stop()
  window.location.pathname = "/preview/overview"
  mount()
  focus(30)
  assert.equal(read.mock.callCount(), 2)
})
