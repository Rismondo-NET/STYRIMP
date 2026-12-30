import test from "node:test"
import assert from "node:assert/strict"
import { customerRedirects, generalChange, generalPath, hostError, hostWarning } from "./general-settings.ts"
import { settingsLimit, canProxySettings, readSettingsBody } from "./settings-access.ts"
import { certificateFileError, uploadFiles } from "./certificate.ts"
import { activityHref } from "./activity.ts"
import { buildCommands, buildLinks } from "./navigation.ts"

const origin = "https://console.example.test"
const admin = { variant: "admin", roles: ["Partner.Admin"] }
const headers = { host: "console.example.test", origin }
const request = (path, body, extra) => new Request(origin + path, { method: "POST", headers: { ...headers, ...extra }, body })

test("General navigation, activity and settings writes are restricted to exact partner admins", () => {
  for (const role of ["Partner.DeviceOperator", "Customer.Admin", "partner.admin", "Partner.Admin"]) {
    const input = { ...admin, roles: [role] }
    const href = role === "Partner.Admin" ? "/msp/settings/general" : undefined
    assert.equal(buildCommands(input).find(command => command.label === "General")?.href, href)
    assert.equal(activityHref(input, { destination: "general" }), href)
    for (const method of ["GET", "POST"]) assert.equal(canProxySettings(request(generalPath), method, input.roles), Boolean(href))
  }
  assert.equal(buildLinks({ ...admin, preview: true }).general, "/preview/general")
  assert.equal(activityHref({ ...admin, variant: "customer" }, { destination: "general" }), undefined)
})

test("both upload routes and general settings enforce origin and streaming limits through the v1 catch-all", async () => {
  for (const [path, limit] of [[generalPath, 4096], ["/api/v1/admin/%67eneral/", 4096],
    ["/api/v1/admin/backups", 4096], ["/api/v1/admin/CERTIFICATE/internal", 4096], ["/api/v1/admin/updates/schedule", 4096],
    ["/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/check", 4096],
    ["/api/v1/admin/client-secrets/PARTNER_CENTER_CLIENT_SECRET/app/prepare", 32768],
    ["/api/v1/admin/client-secrets/CUSTOMER_PORTAL_CLIENT_SECRET/app/switch", 4096],
    ["/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/expiry", 4096], ["/api/v1/admin/client-secrets/PARTNER_CENTER_CLIENT_SECRET/installation", 4096],
    ["/api/v1/admin/CERTIFICATE/preview", 1450000], ["/api/v1/admin/certificate/deployments/", 1450000]]) {
    assert.equal(settingsLimit(origin + path), limit)
    for (const extra of [{ origin: "" }, { origin: "https://other.example.test" }, { "sec-fetch-site": "cross-site" }])
      assert.equal(canProxySettings(request(path, "{}", extra), "POST", admin.roles), false)
    assert.equal((await readSettingsBody(request(path, "x".repeat(limit)), limit)).length, limit)
    assert.equal(await readSettingsBody(request(path, "x".repeat(limit + 1)), limit), null)
    assert.equal(await readSettingsBody(request(path, "{}", { "content-length": String(limit + 1) }), limit), null)
  }
  assert.equal(settingsLimit(origin + "/api/v1/platform-certificate/deployments"), 0)
})

test("external names must be distinct DNS hosts and wildcard coverage spans one label", () => {
  for (const name of ["", "proxy.example.test"]) assert.equal(hostError(name, origin), "")
  for (const name of ["console.example.test", "localhost", "a..b", "127.0.0.1", "x.example.test:443",
    "https://proxy.example.test", "-x.test", "a".repeat(64) + ".test"]) assert.ok(hostError(name, origin))
  assert.equal(hostWarning("a.example.test", ["A.example.test"]), "")
  assert.equal(hostWarning("a.example.test", ["*.example.test"]), "")
  for (const name of ["example.test", "x.y.example.test"]) assert.ok(hostWarning(name, ["*.example.test"]))
  assert.ok(hostWarning("a.example.test", null))
})

test("changes carry the current revision and confirmation only when enabling device changes", () => {
  const values = { externalHostname: "", deviceChanges: false, backgroundJobs: true }
  for (const before of [true, false]) for (const after of [true, false]) {
    const target = { ...values, deviceChanges: after }
    assert.deepEqual(generalChange({ revision: "sample", values: { ...values, deviceChanges: before } }, target),
      { revision: "sample", values: target, confirmDeviceChanges: !before && after })
  }
})

test("certificate size checks precede file reads and PEM submissions omit the password", async () => {
  const file = (size) => new File(["a".repeat(size)], "example.pem")
  assert.equal(certificateFileError(file(1048576), file(32768)), "")
  for (const [chain, key] of [[0, 10], [10, 0], [10, 32769], [1048577, 10]]) assert.ok(certificateFileError(file(chain), file(key)))
  assert.deepEqual(await uploadFiles(file(2), file(3), "unrelated"), { chain: "aa", key: "aaa" })
})

test("customer app redirects include each configured Web host and the console port", () => {
  const callback = "/api/customer-auth/callback/customer"
  const status = { consoleAddress: origin + ":8443/", values: { externalHostname: "access.example.test", customerHostname: "customers.example.test" } }
  assert.deepEqual(customerRedirects(status, true), [origin + ":8443", "https://access.example.test", "https://customers.example.test"].map(x => x + "/api/auth/callback/azure-ad"))
  assert.deepEqual(customerRedirects(status), [origin + ":8443", "https://access.example.test", "https://customers.example.test"].map(x => x + callback))
  assert.deepEqual(customerRedirects({ ...status, values: {} }), [origin + ":8443" + callback])
  assert.deepEqual(customerRedirects(null), [])
})
