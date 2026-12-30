import test from "node:test"
import assert from "node:assert/strict"
import { earlierResult, emptyResult, groupFailures, jobsOff, kinds, noUsageHeading, previousFailure, retryLines, retryText, storedFigures } from "./azure-sync.ts"
import { syncDemo } from "../components/preview/azure-costs.ts"

const states = ["permission", "signin", "temporary", "invalid", "storing", "unknown"]
const links = ["app-registrations", "permission-guide", "region-settings", "failure-guide"]
const when = value => "at " + value

test("a sync that worked without usage is told apart from one that never worked and from one with figures", () => {
  assert.equal(emptyResult(syncDemo("nousage")), "reported-none")
  assert.equal(emptyResult(syncDemo("never")), "never")
  assert.equal(emptyResult(syncDemo("ok")), null)
})

test("an empty success followed by a failure keeps its success time and carries no failure of its own", () => {
  const status = syncDemo("nousage-failed")
  assert.equal(emptyResult(status), "reported-none")
  assert.equal(status.state, "failed")
  assert.ok(status.lastSuccessAt)
  const heading = noUsageHeading(status.lastSuccessAt, when)
  assert.equal(heading, `The last successful sync on at ${status.lastSuccessAt} returned no usage.`)
  assert.doesNotMatch(heading, /last sync succeeded/i)
  assert.match(storedFigures, /^These are the last stored figures\./)
  assert.doesNotMatch(storedFigures, /\d{4}|last successful/)
  assert.equal(syncDemo("nousage").failedPeriods.length, 0)
  assert.equal(syncDemo("nousage").problem, null)
})

test("every failure state names its kind, one step with a known link and a support line of constants", () => {
  for (const state of states) {
    const { failedPeriods } = syncDemo(state)
    assert.ok(failedPeriods.length, state)
    for (const p of failedPeriods) {
      assert.ok(kinds[p.category], state)
      assert.ok(p.nextStep && links.includes(p.link), state)
      assert.equal(p.needsAction, state !== "temporary")
      assert.match(p.diagnostic, /^STYRIMP [0-9A-Za-z.+-]+; azure-sync; period=(current|last); stage=[a-z]+; code=[a-z]+(:[A-Za-z-]+)?; attempt=\d{4}-\d\d-\d\dT\d\d:\d\dZ; failures=\d+$/)
      assert.equal("month" in p || "retry" in p, false)
    }
  }
})

test("periods with the same code share one explanation and keep one support line each", () => {
  const both = groupFailures(syncDemo("permission").failedPeriods)
  assert.equal(both.length, 1)
  assert.deepEqual(both[0].map(p => p.period), ["current", "last"])
  assert.equal(new Set(both[0].map(p => p.diagnostic)).size, 2)
  assert.equal(groupFailures(syncDemo("invalid").failedPeriods).length, 2)
  assert.equal(groupFailures(syncDemo("temporary").failedPeriods).length, 1)
})

test("retry text says that STYRIMP tries again by itself and names the time, nothing about pauses", () => {
  const item = { period: "current", category: "access", nextAttemptAt: "2026-12-27T03:00:00Z" }
  assert.equal(retryText(item, when), "STYRIMP tries again by itself. Next attempt at 2026-12-27T03:00:00Z.")
  assert.equal(retryText({ ...item, nextAttemptAt: null }, when), "STYRIMP tries again by itself.")
  assert.doesNotMatch(retryText(item, when), /minutes|hours|once a day|at once/)
  const other = { ...item, period: "last", nextAttemptAt: "2026-12-26T07:00:00Z" }
  assert.deepEqual(retryLines([item, { ...item, period: "last" }], when).length, 1)
  assert.deepEqual(retryLines([item], when, false), [jobsOff])
  assert.deepEqual(retryLines([item, other], when), [
    "Current billing period: STYRIMP tries again by itself. Next attempt at 2026-12-27T03:00:00Z.",
    "Previous billing period: STYRIMP tries again by itself. Next attempt at 2026-12-26T07:00:00Z.",
  ])
})

test("an older API shows the message and the next attempt as before and keeps the periods apart", () => {
  const old = syncDemo("permission").failedPeriods.map(({ period, problem, stage, reason, message, nextAttemptAt }) => ({ period, problem, stage, reason, message, nextAttemptAt }))
  assert.equal(groupFailures(old).length, 2)
  assert.equal(retryText(old[0], when), "Next attempt at 2026-12-27T03:00:00Z.")
  assert.equal(retryText({ ...old[0], nextAttemptAt: null }, when), "")
})

test("a queued or running sync shows the failure before it as history, never as its own result", () => {
  const status = syncDemo("syncing")
  assert.equal(status.state, "running")
  assert.match(previousFailure(status), /^The sync is running\. The attempt before it failed: The export uses a file format/)
  assert.match(previousFailure({ ...status, state: "waiting" }), /^The sync is queued\./)
  assert.equal(previousFailure(status).split(status.failedPeriods[0].message).length, 2)
  for (const p of status.failedPeriods) assert.match(p.diagnostic, /attempt=unknown; failures=3; result=earlier$/)
  assert.match(previousFailure({ ...status, failedPeriods: undefined, message: "Old message." }), /failed: Old message\. This page/)
  for (const other of [syncDemo("invalid"), syncDemo("running"), syncDemo("ok"), { ...status, enabled: false }]) assert.equal(previousFailure(other), null)
  assert.match(earlierResult, /before STYRIMP last started/)
})
