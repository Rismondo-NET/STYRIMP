import assert from "node:assert/strict"
import { test } from "node:test"
import { createCustomerFixtureRequest } from "../components/preview/customer-request.ts"

const customer = {
  id: "preview-customer", name: "Example customer", tenantId: "00000000-0000-0000-0000-000000000001",
  status: "active", userCount: 1, allowedModules: ["autopilot"],
  autopilotPartnerCenterSyncEnabled: false, autopilotPartnerCenterDeviceCount: 8,
  autopilotPartnerCenterSyncEligibleDeviceCount: 5, licensesSyncEnabled: false, licensesCommerceMode: "view_only",
}
const user = { userId: "preview-user", entraOid: "preview-oid", displayName: "Example user", email: "user@example.invalid", role: "Customer.Viewer" }
const setup = () => createCustomerFixtureRequest([customer], { [customer.id]: [user] })
const update = (method, body) => ({ method, body: JSON.stringify(body), headers: { "Content-Type": "application/json" } })
const base = `/api/admin/customers/${customer.id}`

test("customer preview sessions keep changes local and independent", async () => {
  const first = setup(), second = setup()
  await first(`${base}/suspend`, { method: "POST" })
  assert.equal((await (await first(base)).json()).customer.status, "suspended")
  assert.equal((await (await second(base)).json()).customer.status, "active")
  assert.equal(customer.status, "active")
  await first(`/api/v1/admin/customers/${customer.id}/reactivate`, { method: "POST" })
  assert.equal((await (await first(base)).json()).customer.status, "active")
})

test("tenant verification suggests a name and creation accepts an edited name", async () => {
  const request = setup()
  for (const body of [{ name: "", tenantId: customer.tenantId }, { name: "New customer", tenantId: "invalid" }]) {
    assert.equal((await request("/api/admin/customers", update("POST", body))).status, 400)
  }
  assert.equal((await request("/api/admin/customers", update("POST", { name: "Duplicate", tenantId: customer.tenantId }))).status, 409)
  const verified = await request("/api/v1/admin/customers/verify", update("POST", { tenantId: "00000000-0000-0000-0000-000000000002" }))
  assert.equal((await verified.json()).name, "Preview customer")
  const created = await request("/api/admin/customers", update("POST", { name: "New customer", tenantId: "00000000-0000-0000-0000-000000000002" }))
  assert.equal(created.status, 201)
  const result = await created.json()
  assert.equal(result.name, "New customer")
  assert.equal((await (await request("/api/admin/customers")).json()).length, 2)
  assert.deepEqual((await (await request(`/api/admin/customers/${result.id}`)).json()).users, [])
})

test("module and scheduled-sync updates persist in subsequent detail and list reads", async () => {
  const request = setup()
  await request(`${base}/modules`, update("PATCH", { allowedModules: ["autopilot", "licenses"] }))
  await request(base, update("PATCH", { enabled: true }))
  const detail = (await (await request(base)).json()).customer
  const listed = (await (await request("/api/admin/customers")).json())[0]
  assert.deepEqual(detail.allowedModules, ["autopilot", "licenses"])
  assert.equal(listed.autopilotPartnerCenterSyncEnabled, true)
})

test("manual sync returns a snapshot and preserves stored inventory counts", async () => {
  const request = setup()
  const result = await (await request(`${base}/autopilot-partner-center-sync/run`, { method: "POST" })).json()
  assert.equal(result.syncedDeviceCount, 8)
  assert.equal(result.syncEligibleDeviceCount, 5)
  assert.ok(!Number.isNaN(Date.parse(result.completedAt)))
  assert.equal((await (await request(base)).json()).customer.autopilotPartnerCenterLastSyncedAt, result.completedAt)
})

test("roles are updated only for a provisioned user of the selected customer", async () => {
  const request = setup()
  assert.equal((await request(`${base}/users/missing/role`, update("POST", { role: "Customer.DeviceOperator" }))).status, 404)
  assert.equal((await request(`${base}/users/${user.userId}/role`, update("POST", { role: "Partner.Admin" }))).status, 400)
  assert.equal((await request(`${base}/users/${user.userId}/role`, update("POST", { role: "Customer.DeviceOperator" }))).status, 200)
  assert.equal((await (await request(base)).json()).users[0].role, "Customer.DeviceOperator")
  assert.equal(user.role, "Customer.Viewer")
})

test("a stale permission switch cannot overwrite a more recent change", async () => {
  const request = setup()
  const save = allowedModules => request(base + "/modules", update("PATCH", { originalAllowedModules: ["autopilot"], allowedModules }))
  assert.equal((await save(["autopilot", "costs"])).status, 200)
  assert.equal((await save(["autopilot", "licenses"])).status, 409)
  assert.deepEqual((await (await request(base)).json()).customer.allowedModules, ["autopilot", "costs"])
})
