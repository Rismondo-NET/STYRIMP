import test from "node:test"
import assert from "node:assert/strict"
import { emptyResult, fromLastSuccess, kinds, retryText } from "./azure-sync.ts"
import { syncDemo } from "../components/preview/azure-costs.ts"

const states = ["permission", "signin", "temporary", "invalid", "storing", "unknown"]
const links = ["app-registrations", "permission-guide", "region-settings", "failure-guide"]

test("a sync that worked without usage is told apart from one that never worked and from one with figures", () => {
  assert.equal(emptyResult(syncDemo("nousage")), "reported-none")
  assert.equal(emptyResult(syncDemo("never")), "never")
  assert.equal(emptyResult(syncDemo("ok")), null)
  assert.equal(emptyResult({ ...syncDemo("permission"), months: [] }), "reported-none")
})

test("only months of a failed period are marked as the last good figures", () => {
  assert.deepEqual(["2026-12", "2026-11"].map(m => fromLastSuccess(syncDemo("temporary"), m)), [true, false])
  assert.deepEqual(["2026-12", "2026-11"].map(m => fromLastSuccess(syncDemo("permission"), m)), [true, true])
  assert.deepEqual(["2026-12", "2026-11"].map(m => fromLastSuccess(syncDemo("ok"), m)), [false, false])
  assert.deepEqual(["2026-12", "2026-11"].map(m => fromLastSuccess(syncDemo("off"), m)), [false, false])
  // An older API names no period: every row is marked.
  assert.equal(fromLastSuccess({ ...syncDemo("stale") }, "2026-11"), true)
})

test("every failure state names its kind, one step with a known link, the retry rule and a support line of constants", () => {
  for (const state of states) {
    const { failedPeriods } = syncDemo(state)
    assert.ok(failedPeriods.length, state)
    for (const p of failedPeriods) {
      assert.ok(kinds[p.category], state)
      assert.ok(p.nextStep && links.includes(p.link), state)
      assert.equal(p.needsAction, state !== "temporary")
      assert.match(p.diagnostic, /^STYRIMP [0-9A-Za-z.+-]+; azure-sync; period=(current|last); stage=[a-z]+; code=[a-z]+(:[A-Za-z-]+)?; attempt=\d{4}-\d\d-\d\dT\d\d:\d\dZ; failures=\d+$/)
    }
  }
})

test("retry text says that STYRIMP retries by itself, and when", () => {
  const when = value => "at " + value
  const daily = retryText({ retry: "daily", nextAttemptAt: "2026-12-27T03:00:00Z" }, when)
  assert.match(daily, /tries again by itself once a day\. Next attempt at 2026-12-27T03:00:00Z\./)
  assert.match(daily, /Sync now/)
  assert.match(retryText({ retry: "backoff", nextAttemptAt: null }, when), /5 minutes up to 4 hours\. At the latest at the daily run, 03:00 UTC\./)
})

test("the access kind is never the label of a result without an error", () => {
  assert.equal(syncDemo("nousage").failedPeriods.length, 0)
  assert.equal(syncDemo("nousage").problem, null)
})
