import assert from "node:assert/strict"
import test from "node:test"
import { activityByDay, activityHref, activityPath, results, visibleAreas } from "./activity.ts"

test("date filters and day headings follow Vienna even outside its time zone across daylight saving", () => {
  const prior = process.env.TZ
  try {
    process.env.TZ = "America/Chicago"
    for (const [day, start, end] of [
      ["29.03.2026", "2026-03-28T23:00:00.000Z", "2026-03-29T22:00:00.000Z"],
      ["25.10.2026", "2026-10-24T22:00:00.000Z", "2026-10-25T23:00:00.000Z"],
    ]) {
      const url = new URL(activityPath("admin", null, `from=${day}&to=${day}`), "https://example.test")
      assert.equal(url.searchParams.get("from"), start)
      assert.equal(url.searchParams.get("to"), end)
      const items = [end, new Date(Date.parse(end) - 1).toISOString(), start].map((createdAt) => ({ createdAt }))
      assert.deepEqual(activityByDay(items).map(([, group]) => group), [[items[0]], items.slice(1)])
    }
    assert.throws(() => activityPath("admin", null, "from=2026-02-31"), RangeError)
  } finally {
    if (prior === undefined) delete process.env.TZ
    else process.env.TZ = prior
  }
})

test("paging preserves the filters and a portal address cannot select a different tenant", () => {
  const filters = "customerId=b&actor=A%26B&result=failure&area=devices"
  assert.equal(activityPath("admin", "c", filters, "page+2"), "/api/v1/admin/activity?actor=A%26B&result=failure&area=devices&customerId=c&cursor=page%2B2")
  assert.equal(activityPath("admin", null, filters), "/api/v1/admin/activity?actor=A%26B&result=failure&area=devices")
  assert.equal(activityPath("customer", "a", filters), "/api/v1/customers/a/activity?actor=A%26B&result=failure&area=devices")
  assert.throws(() => activityPath("customer", null, filters))
})

test("links go to the row’s own customer and respect roles and module access", () => {
  const admin = { variant: "admin", roles: ["Partner.DeviceOperator"], customerId: "a" }
  const viewer = { variant: "customer", roles: ["Customer.Viewer"] }
  const request = { destination: "orders", customerId: "b" }
  assert.equal(activityHref(admin, request), "/msp/orders?customerId=b")
  assert.equal(activityHref(admin, { destination: "devices" }), undefined)
  assert.equal(activityHref(admin, { destination: "settings" }), undefined)
  assert.equal(activityHref(admin, { destination: "updates" }), undefined)
  assert.equal(activityHref({ ...admin, roles: ["Partner.Admin"] }, { destination: "updates" }), "/msp/settings/updates?customerId=a")
  assert.equal(activityHref(viewer, request), undefined)
  assert.equal(activityHref({ ...viewer, licensesEnabled: true }, request), "/orders")
  assert.equal(activityHref({ ...viewer, azureEnabled: true }, request), "/orders")
  assert.equal(activityHref({ ...viewer, azureEnabled: true }, { destination: "subscriptions" }), undefined)
  assert.equal(activityHref(viewer, { destination: "devices" }), undefined)
  assert.equal(activityHref({ ...viewer, autopilotEnabled: true }, { destination: "devices" }), "/devices/autopilot/devices")
})

test("the area filter offers only what the reader can see", () => {
  const keys = (input) => visibleAreas(input).map(([key]) => key)
  assert.deepEqual(keys({ variant: "customer", roles: ["Customer.DeviceOperator"], autopilotEnabled: true }), ["devices"])
  const azure = { variant: "customer", roles: ["Customer.LicenseManager"], azureEnabled: true }
  assert.deepEqual(visibleAreas(azure), [["licenses", "Azure"]])
  assert.deepEqual(visibleAreas({ ...azure, licensesEnabled: true }), [["licenses", "Licenses"]])
  assert.deepEqual(keys({ variant: "customer", roles: ["Customer.Admin"], autopilotEnabled: true, licensesEnabled: true }), ["devices", "licenses", "users"])
  assert.deepEqual(keys({ variant: "admin", roles: ["Partner.DeviceOperator"] }), ["devices"])
  assert.equal(keys({ variant: "admin", roles: ["Partner.Admin"] }).length, 8)
})

test("live requests open the matching order and started events are named", () => {
  const item = { destination: "orders", customerId: "b", requestId: "id&x" }
  assert.equal(activityHref({ variant: "admin", roles: ["Partner.Admin"] }, item), "/msp/orders?customerId=b&requestId=id%26x")
  assert.equal(activityHref({ variant: "customer", licensesEnabled: true, roles: ["Customer.Viewer"] }, item), "/orders?requestId=id%26x")
  assert.equal(activityHref({ variant: "customer", azureEnabled: true, roles: ["Customer.Viewer"] }, item), "/orders?requestId=id%26x")
  assert.equal(results.requested, "Started")
  assert.throws(() => activityPath("admin", null, "from=31.02.2026"), RangeError)
})

test("only partner administrators can filter change request activity", () => {
  const filter = roles => visibleAreas({ variant: "admin", roles }).find(([key]) => key === "requests")
  assert.deepEqual(filter(["Partner.Admin"]), ["requests", "Change requests"])
  assert.equal(filter(["Partner.DeviceOperator"]), undefined)
})
