import test from "node:test"
import assert from "node:assert/strict"
import { resultText, stage, stages, updateActions, updateBody, updateBusy, tokenError } from "./updates.ts"
import { buildCommands } from "./navigation.ts"

const release = { version: "1.2.3", releaseId: 31, notes: "Plain text" }

test("only partner administrators have the platform updates command", () => {
  const commands = (variant, role) => buildCommands({ variant, roles: [role] }).filter(item => item.label === "Platform updates")
  assert.equal(commands("admin", "Partner.Admin")[0].href, "/admin/settings/updates")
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
