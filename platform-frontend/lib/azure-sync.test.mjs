import test from "node:test"
import assert from "node:assert/strict"
import { emptyResult, failedLines, failedText, groupFailures, jobsOff, kinds, nextCheck, noUsageHeading, periodStatus, reportWatch, syncSummary, progress, retryLines, retryText, storedFigures } from "./azure-sync.ts"
import { syncDemo } from "../components/preview/azure-costs.ts"

const states = ["permission", "signin", "temporary", "invalid", "storing", "unknown"]
const links = ["app-registrations", "permission-guide", "region-settings", "failure-guide"]
const beforeRetry = Date.parse("2026-12-26T01:00:00Z")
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
  assert.equal(retryText(item, when, beforeRetry), "STYRIMP tries again by itself. Earliest retry at 2026-12-27T03:00:00Z.")
  assert.equal(retryText({ ...item, nextAttemptAt: null }, when), "STYRIMP tries again by itself.")
  assert.doesNotMatch(retryText(item, when, beforeRetry), /minutes|hours|once a day|at once/)
  const other = { ...item, period: "last", nextAttemptAt: "2026-12-26T07:00:00Z" }
  assert.deepEqual(retryLines([item, { ...item, period: "last" }], when).length, 1)
  assert.deepEqual(retryLines([item], when, false), [jobsOff])
  assert.deepEqual(retryLines([item, other], when, true, beforeRetry), [
    "Current billing period: STYRIMP tries again by itself. Earliest retry at 2026-12-27T03:00:00Z.",
    "Previous billing period: STYRIMP tries again by itself. Earliest retry at 2026-12-26T07:00:00Z.",
  ])
})

test("an older API shows the message and the next attempt as before and keeps the periods apart", () => {
  const old = syncDemo("permission").failedPeriods.map(({ period, problem, stage, reason, message, nextAttemptAt }) => ({ period, problem, stage, reason, message, nextAttemptAt }))
  assert.equal(groupFailures(old).length, 2)
  assert.equal(retryText(old[0], when, beforeRetry), "Earliest retry at 2026-12-27T03:00:00Z.")
  assert.equal(retryText({ ...old[0], nextAttemptAt: null }, when), "")
})

test("stored failures stay visible while a sync runs and name their own time and version", () => {
  const status = syncDemo("syncing")
  assert.match(progress(status), /^A sync is running\. .*last stored failures\.$/)
  assert.match(progress({ ...status, state: "waiting" }), /^A sync is queued\./)
  for (const other of [syncDemo("invalid"), syncDemo("ok"), { ...status, enabled: false }]) assert.equal(progress(other), null)
  const [item] = status.failedPeriods
  assert.equal(failedText(item, when), "Failed at 2026-12-26T03:08:00Z with version 0.4.20.")
  assert.equal(failedText({ ...item, failedVersion: null }, when), "Failed at 2026-12-26T03:08:00Z.")
  assert.match(failedText({ ...item, failedAt: null }, when), /older version/)
  const old = { ...item }
  delete old.failedAt
  assert.equal(failedText(old, when), "")
  assert.deepEqual(failedLines([old], when), [])
  assert.equal(failedLines([item, { ...item, period: "last" }], when).length, 1)
  assert.deepEqual(failedLines([item, { ...item, period: "last", failedAt: "later" }], when),
    ["Current billing period: Failed at 2026-12-26T03:08:00Z with version 0.4.20.", "Previous billing period: Failed at later with version 0.4.20."])
})

test("progress distinguishes a published month, preparation, a queued invoice and a failed period", () => {
  const partial = syncDemo("partial")
  assert.equal(partial.lastSuccessAt, null)
  assert.equal(partial.months.length, 1)
  assert.equal(syncSummary(partial), "Current-month estimates are available. Microsoft is still preparing the previous month.")
  assert.match(periodStatus(partial.periods[1], when), /requested at 2026-/)
  assert.match(syncSummary(syncDemo("invoice-first")), /invoices first/)
  assert.equal(periodStatus(syncDemo("running").periods[1], when), "Waiting for its turn")
  assert.match(periodStatus(syncDemo("temporary").periods[0], when), /failed/)
  assert.match(periodStatus(syncDemo("empty").periods[0], when), /No usage/)
  assert.equal(syncSummary({ ...partial, backgroundJobs: false }), null)
})

test("earliest checks and failed-period retries never show elapsed times", () => {
  const status = syncDemo("partial")
  const at = "2026-12-23T03:09:25Z"
  const now = Date.parse(at)
  assert.equal(nextCheck({ ...status, earliestCheckAt: at }, now - 1, when), when(at))
  assert.equal(nextCheck({ ...status, earliestCheckAt: at }, now, when), "In progress")
  assert.equal(nextCheck({ ...status, earliestCheckAt: null, state: "waiting" }, now, when), "Due now")
  assert.equal(nextCheck({ ...status, backgroundJobs: false }, now, when), "Not scheduled")
  assert.equal(nextCheck({ ...status, nextAttemptAt: at }, now + 1, when), "In progress")
  assert.doesNotMatch(retryText({ category: "access", nextAttemptAt: at }, when, now), /2026/)
})

test("report watch changes at publication and stops once work finishes", () => {
  const running = syncDemo("running")
  assert.notEqual(reportWatch(running), null)
  assert.equal(reportWatch(running), reportWatch({ ...running, nextAttemptAt: null }))
  const partial = syncDemo("partial")
  // The other month can still be failed when Microsoft accepts a retry.
  const mixed = { ...syncDemo("temporary"), periods: [syncDemo("temporary").periods[0], partial.periods[1]] }
  assert.notEqual(reportWatch(mixed), null)
  assert.notEqual(reportWatch(running), reportWatch(partial))
  assert.notEqual(reportWatch(partial), reportWatch({ ...partial, months: [{ ...partial.months[0], syncedAt: "later" }] }))
  for (const state of ["off", "ok", "temporary", "empty"]) assert.equal(reportWatch(syncDemo(state)), null)
  assert.equal(reportWatch({ ...partial, backgroundJobs: false }), null)
})
