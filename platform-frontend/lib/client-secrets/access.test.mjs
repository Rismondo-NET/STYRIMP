import assert from "node:assert/strict"
import test from "node:test"
import { hasPartnerAdminRole, isSameOriginMutation } from "./access.mjs"

test("only the exact Partner.Admin role can see credential settings", () => {
  for (const roles of [undefined, [], ["Customer.Admin"], ["Customer.Viewer"], ["Customer.DeviceOperator"], ["Partner.DeviceOperator"], ["partner.admin"]]) assert.equal(hasPartnerAdminRole(roles), false)
  assert.equal(hasPartnerAdminRole(["Partner.Admin"]), true)
})

function request(extra = {}) {
  return { url: "http://127.0.0.1:3000/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET", headers: new Headers({ host: "127.0.0.1:3000", "x-forwarded-host": "console.example.test", "x-forwarded-proto": "https", origin: "https://console.example.test", ...extra }) }
}

test("same-origin mutations work behind the configured application proxy", () => {
  assert.equal(isSameOriginMutation(request()), true)
  assert.equal(isSameOriginMutation(request({ "x-forwarded-host": "external.example.test", origin: "https://external.example.test" })), true)
  assert.equal(isSameOriginMutation({ url: "http://localhost:3000/api/v1/admin/client-secrets", headers: new Headers({ host: "localhost:3000", origin: "http://localhost:3000" }) }), true)
})

test("missing, null, cross-site, malformed and mismatched origins are rejected", () => {
  for (const extra of [{ origin: "" }, { origin: "null" }, { origin: "https://attacker.example.test" }, { origin: "http://console.example.test" }, { origin: "https://console.example.test/path" }, { "sec-fetch-site": "cross-site" }]) {
    assert.equal(isSameOriginMutation(request(extra)), false)
  }
})
