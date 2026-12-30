import test from "node:test"
import assert from "node:assert/strict"
import { startingVersion, connectionAge, installationSnapshot, restoreInstallation, measuredDownload, resultText, stage, stages, updateActions, updateBody, updateBusy, tokenError } from "./updates.ts"
import { buildCommands } from "./navigation.ts"

const release = { version: "1.2.3", releaseId: 31, notes: "Plain text" }

test("only partner administrators have the platform updates command", () => {
  const commands = (variant, role) => buildCommands({ variant, roles: [role] }).filter(item => item.label === "Platform updates")
  assert.equal(commands("admin", "Partner.Admin")[0].href, "/msp/settings/updates")
  for (const role of ["partner.admin", "Partner.DeviceOperator", "Customer.Viewer"]) assert.deepEqual(commands("admin", role), [])
  assert.deepEqual(commands("customer", "Partner.Admin"), [])
})

test("install and cancel are available only for the prepared release", () => {
  assert.deepEqual(updateActions({ state: "prepared", release }, 0), ["install", "cancel"])
  assert.deepEqual(updateActions({ state: "prepared" }, 0), [])
  assert.deepEqual(updateActions({ state: "available", release }, 0), ["check", "prepare"])
  assert.deepEqual(updateActions({ state: "current" }, 0), ["check"])
  assert.deepEqual(updateActions({ state: "failed", retryAt: "2030-01-01" }, 0), [])
  for (const state of ["installing", "checking", "preparing", "recovery", "unavailable", "unconfigured"]) {
    assert.deepEqual(updateActions({ state, release }, 0), [])
  }
  assert.deepEqual(updateBody("check", release), {})
  for (const action of ["prepare", "install", "cancel"]) {
    assert.deepEqual(updateBody(action, release), { version: release.version, releaseId: release.releaseId })
  }
})

test("progress distinguishes building, backup, trial and committed restart", () => {
  for (const state of ["installing", "preparing", "checking"]) assert.equal(updateBusy(state), true)
  assert.equal(updateBusy("complete"), false)
  assert.deepEqual(["build", "backup", "trial", "start"].map(step => stage({ state: "installing", step })), [2, 3, 4, 5])
  assert.equal(stage({ state: "complete" }), stages.length)
  assert.equal(stage({ state: "failed" }), -1)
})

test("adding a token validates it and removal keeps public updates available", () => {
  assert.equal(tokenError("github_pat_11AA_bb"), "")
  const result = { action: "source", state: "available", message: null }
  assert.equal(resultText(result), "GitHub token saved.")
  for (const state of ["ready", "unconfigured"]) assert.equal(resultText({ ...result, state }), "GitHub token removed.")
  assert.deepEqual(updateActions({ state: "ready", connected: true, tokenStored: false }, 0), ["check"])
  assert.equal(resultText({ ...result, message: "GitHub refused access." }), "Changing GitHub access failed.")
  assert.equal(resultText({ action: "install", version: "0.2.0", state: "complete" }), "Installation of 0.2.0 completed.")
  for (const token of ["", "two tokens", "a'b", "x".repeat(513)])
    assert.match(tokenError(token), /complete/)
})

test("only measured release bytes yield a percentage", () => {
  const progress = { done: 99, total: 101 }
  assert.equal(measuredDownload({ state: "preparing", progress }).percent, 98)
  for (const sample of [undefined, { done: -1, total: 5 }, { done: 6, total: 5 }, { done: 0, total: 0 }, { done: 1.5, total: 5 }])
    assert.equal(measuredDownload({ state: "preparing", progress: sample }), undefined)
  assert.equal(measuredDownload({ state: "installing", progress }), undefined)
})

test("reconnection remembers only the confirmed step and version pair", () => {
  const value = installationSnapshot({ state: "installing", installedVersion: "1.2.3", fromVersion: "1.2.2", release, step: "start" })
  assert.deepEqual(JSON.parse(value), { from: "1.2.2", to: "1.2.3", step: "start" })
  const restored = restoreInstallation(value)
  assert.equal(restored.installedVersion, "1.2.2")
  assert.equal(restored.release.version, "1.2.3")
  assert.equal(stage(restored), 5)
  assert.equal(installationSnapshot({ ...restored, state: "complete" }), undefined)
  for (const invalid of ["{", null, value.replace("start", "unknown"), value.replace("1.2.2", "invalid")])
    assert.equal(restoreInstallation(invalid), null)
})

test("stopped steps reflect the host failure or recovery phase", () => {
  assert.equal(stage({ state: "failed", cause: "build" }), 2)
  assert.equal(stage({ state: "failed", cause: "backup" }), 3)
  assert.equal(stage({ state: "recovery", step: "restart" }), 3)
  assert.equal(stage({ state: "installing", step: "restart" }), 3)
  assert.equal(stage({ state: "failed", cause: "trial" }), 4)
  assert.equal(stage({ state: "failed", lastResult: { action: "prepare" } }), 1)
  assert.equal(stage({ state: "recovery", step: "restore" }), 4)
  assert.equal(stage({ state: "recovery", cause: "forward" }), 5)
})

test("older hosts never repeat the target version as the starting version", () => {
  const status = { installedVersion: release.version, release }
  assert.equal(startingVersion(status), null)
  assert.equal(startingVersion({ ...status, fromVersion: "1.2.2" }), "1.2.2")
})

test("offline guidance uses the last confirmed answer across reloads", () => {
  const status = { state: "installing", installedVersion: "1.2.2", release, step: "backup" }
  const saved = restoreInstallation(installationSnapshot(status, 100000))
  assert.equal(saved.confirmedAt, 100000)
  assert.match(connectionAge(1000, true), /less than a minute/)
  assert.equal(connectionAge(399999 - saved.confirmedAt, true), "Last confirmed 4 minutes ago.")
  assert.match(connectionAge(400000 - saved.confirmedAt, true), /5 minutes ago.*styrimp-updater.service/)
  assert.doesNotMatch(connectionAge(400000 - saved.confirmedAt, false), /updater/)
})
