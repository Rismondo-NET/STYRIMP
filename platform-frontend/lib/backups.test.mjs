import test from "node:test"
import assert from "node:assert/strict"
import { backupSize, backupStamp, validSchedule } from "./backups.ts"
import { activityHref } from "./activity.ts"
import { buildCommands, buildLinks } from "./navigation.ts"

test("file stamps keep UTC seconds across a Vienna date change", () => {
  assert.equal(backupStamp("2026-07-01T00:01:09+02:00"), "20260630-220109")
  assert.equal(backupStamp("invalid"), "—")
})

test("backup settings, search and activity links are administrator-only", () => {
  const admin = { variant: "admin", roles: ["Partner.Admin"] }
  for (const role of ["Partner.DeviceOperator", "Customer.Admin", "partner.admin", "Partner.Admin"]) {
    const input = { ...admin, roles: [role] }
    const href = role === "Partner.Admin" ? "/msp/settings/backups" : undefined
    assert.equal(buildCommands(input).find(item => item.label === "Backups")?.href, href)
    assert.equal(activityHref(input, { destination: "backups" }), href)
  }
  assert.equal(activityHref({ ...admin, variant: "customer" }, { destination: "backups" }), undefined)
  assert.equal(buildLinks({ ...admin, preview: true }).backups, "/preview/backups")
})

test("backup retention and wall time have strict bounds and sizes use binary units", () => {
  for (const keep of [1, 90]) for (const time of ["00:00", "02:30", "23:59"]) assert.ok(validSchedule({ keep, time }))
  for (const keep of [0, 91, 4.5, NaN]) assert.equal(validSchedule({ keep, time: "03:00" }), false)
  for (const time of ["2:30", "24:00", "02:60", ""]) assert.equal(validSchedule({ keep: 3, time }), false)
  assert.equal(backupSize(0), "0 B")
  assert.equal(backupSize(1.5 * 1024 ** 3), "1.5 GiB")
})
