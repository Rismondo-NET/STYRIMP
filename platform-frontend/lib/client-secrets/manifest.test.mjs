import { test } from "node:test"
import assert from "node:assert/strict"
import { checkManifest, manifestLimit, oversized, roles, graphScopes } from "./manifest.ts"

const clientId = "11111111-1111-1111-1111-111111111111"
const scope = "22222222-2222-2222-2222-222222222222"
const graph = "00000003-0000-0000-c000-000000000000"
const msp = { key: "AZURE_AD_CLIENT_SECRET", clientId }
const portal = { key: "CUSTOMER_PORTAL_CLIENT_SECRET", clientId }
const partner = { key: "PARTNER_CENTER_CLIENT_SECRET", clientId }
const uri = "https://console.example.test:8443/api/auth/callback/azure-ad"
function good(app = msp) {
  return {
    appId: clientId, signInAudience: app === portal ? "AzureADMultipleOrgs" : "AzureADMyOrg",
    api: { oauth2PermissionScopes: [{ id: scope, value: "access_as_user", type: "Admin", isEnabled: true }], requestedAccessTokenVersion: 2 },
    identifierUris: ["api://" + clientId], web: { redirectUris: [uri], implicitGrantSettings: {} },
    appRoles: roles.map(value => ({ value, allowedMemberTypes: ["User"], isEnabled: true })),
    optionalClaims: { accessToken: ["acct", "amr", "email"].map(name => ({ name })) },
    requiredResourceAccess: [
      { resourceAppId: graph, resourceAccess: Object.values(graphScopes).map(id => ({ id, type: "Scope" })) },
      { resourceAppId: clientId, resourceAccess: [{ id: scope, type: "Scope" }] },
    ],
  }
}
const run = (m, app = msp) => checkManifest(JSON.stringify(m), app, [uri])
const changes = result => result.rows.filter(row => row.status === "Needs a change").map(row => row.name)

test("configured apps compare settings only, including either MSP token version", () => {
  for (const app of [msp, portal, partner]) {
    const result = run(app === partner ? { appId: clientId } : good(app), app)
    assert.equal(result.error, undefined)
    assert.deepEqual(changes(result), [])
    assert.ok(result.rows.some(row => row.status === "Check separately"))
  }
  for (const version of [null, 1]) {
    const m = good()
    m.api.requestedAccessTokenVersion = version
    assert.deepEqual(changes(run(m)), [])
  }
  assert.match(JSON.stringify(run(good(portal), { ...portal, clientId: null })), /No client ID saved/)
  assert.match(JSON.stringify(checkManifest(JSON.stringify(good()), msp, [])), /Console address unavailable/)
})

for (const [name, mutate] of [
  ["Application ID", m => m.appId = scope],
  ["Account type", m => m.signInAudience = "AzureADMultipleOrgs"],
  ["Application ID URI", m => m.identifierUris = ["api://" + scope]],
  ["access_as_user", m => m.api.oauth2PermissionScopes[0].type = "User"],
  ["access_as_user", m => m.api.oauth2PermissionScopes[0].isEnabled = false],
  ["access_as_user", m => m.api.oauth2PermissionScopes[0].id = "invalid"],
  ["My APIs · access_as_user", m => m.requiredResourceAccess[1].resourceAccess[0].id = clientId],
  ["Microsoft Graph · openid", m => m.requiredResourceAccess[0].resourceAccess[0].type = "Role"],
  ["Microsoft Graph · email", m => m.requiredResourceAccess[0].resourceAppId = scope],
  ["Partner.Admin", m => m.appRoles[0].value = "partner.Admin"],
  ["Partner.Admin", m => m.appRoles[0].isEnabled = false],
  ["Partner.DeviceOperator", m => m.appRoles.at(-1).allowedMemberTypes.push("Application")],
  ["Public client flows", m => m.isFallbackPublicClient = true],
  ["Implicit grant", m => m.web.implicitGrantSettings.enableIdTokenIssuance = true],
  ["Implicit grant", m => m.web.implicitGrantSettings.enableAccessTokenIssuance = true],
]) test("flags " + name, () => {
  const m = good()
  mutate(m)
  assert.ok(changes(run(m)).includes(name))
})

test("the MSP guide and manifest require only the two staff roles", () => {
  assert.deepEqual(roles, ["Partner.Admin", "Partner.DeviceOperator"])
  assert.deepEqual(changes(run(good())), [])
  assert.deepEqual(changes(run({ ...good(), appRoles: [] })), roles)
})

test("customer claims and token version", () => {
  const m = good(portal)
  m.api.requestedAccessTokenVersion = 1
  m.optionalClaims.accessToken = [{ name: "idtyp" }]
  assert.deepEqual(changes(run(m, portal)), ["Access token version", "acct", "amr", "No idtyp claim"])
})

test("billing is optional and requires application access", () => {
  const item = { id: "7c3e1994-38ff-4412-a99b-9369f6bb7706", type: "Scope" }
  const m = { appId: clientId, requiredResourceAccess: [{ resourceAppId: graph, resourceAccess: [item] }] }
  assert.deepEqual(changes(run(m, partner)), ["PartnerBilling.Read.All"])
  item.type = "Role"
  assert.deepEqual(changes(run(m, partner)), [])
})

test("missing and different Web addresses, extra addresses only a hint", () => {
  for (const [address, reason] of [[uri + "/", "Trailing slash"], [uri.replace("https", "http"), "HTTP instead"],
    [uri.replace("console", "*"), "Wildcard"], [uri.replace(":8443", ""), "Different host"], [uri + "x", "Different path"]]) {
    const m = good()
    m.web.redirectUris = [address]
    assert.ok(changes(run(m)).includes(uri))
    assert.ok(JSON.stringify(run(m)).includes(reason))
  }
  const m = good()
  m.web.redirectUris.push("https://other.example.test/app")
  assert.deepEqual(changes(run(m)), [])
  assert.ok(run(m).rows.some(row => row.status === "Hint"))
})

test("old formats, invalid JSON, nested and oversized input", () => {
  for (const key of ["replyUrlsWithType", "accessTokenAcceptedVersion", "oauth2Permissions"])
    assert.match(run({ [key]: null }).error, /Azure AD Graph.*Microsoft Graph/)
  for (const text of ["{", "null", "[]", "{}", '"x"']) assert.ok(checkManifest(text, msp, []).error)
  assert.equal(checkManifest("é".repeat(manifestLimit), msp, []).error, oversized)
  assert.ok(checkManifest('{"nested":' + "[".repeat(20000) + "]".repeat(20000) + "}", msp, []).error)
  assert.ok(changes(run({ appId: null, api: [], web: 1, appRoles: [null], requiredResourceAccess: [0] })).length)
})

test("credentials, arbitrary names and URL data never enter results", () => {
  const m = good()
  m.displayName = "<img onerror=alert(1)>"
  m.appRoles[0].value = m.displayName
  m.passwordCredentials = [{ secretText: null, hint: "hidden" }]
  m.keyCredentials = [{ key: null }]
  assert.equal(run(m).warning, undefined)
  m.passwordCredentials[0].secretText = "hidden"
  m.web.redirectUris.push(uri + "?secret=hidden")
  assert.ok(run(m).warning)
  assert.doesNotMatch(JSON.stringify(run(m)), /hidden|img|onerror|Credentials/)
  assert.ok(run({ appId: clientId, passwordCredentials: [{ value: "hidden" }] }).warning)
  assert.ok(run({ appId: clientId, keyCredentials: [{ key: "hidden" }] }).warning)
})

test("permissions STYRIMP does not use are named by number, strict where consent reaches customers", () => {
  const other = "33333333-3333-3333-3333-333333333333"
  const extra = (app, type) => {
    const m = app === partner ? { appId: clientId, requiredResourceAccess: [] } : good(app)
    m.requiredResourceAccess.push({ resourceAppId: graph, resourceAccess: [{ id: other, type }] })
    return run(m, app).rows.find(row => row.name === "Extra permissions")
  }
  for (const [app, type, status] of [[portal, "Role", "Needs a change"], [portal, "Scope", "Needs a change"],
    [msp, "Role", "Needs a change"], [msp, "Scope", "Hint"], [partner, "Role", "Hint"]]) {
    const row = extra(app, type)
    assert.equal(row.status, status, app.key + type)
    assert.match(row.detail, /^1 not used by STYRIMP/)
    assert.ok(!row.detail.includes(other))
  }
  const billing = good(portal)
  billing.requiredResourceAccess[0].resourceAccess.push({ id: "7c3e1994-38ff-4412-a99b-9369f6bb7706", type: "Role" })
  assert.deepEqual(changes(run(billing, portal)), ["Extra permissions"])
  const delegated = { appId: clientId, requiredResourceAccess: [{ resourceAppId: graph, resourceAccess: [{ id: "8804798e-5934-4e30-8ce3-ef88257cecd4", type: "Scope" }] }] }
  assert.deepEqual(changes(run(delegated, partner)), ["PartnerBilling.Read.All"])
})

test("other platforms, role spelling, harmless slashes and secrets in lists", () => {
  const spa = app => { const m = good(app); m.spa = { redirectUris: ["https://other.example.test"] }; return run(m, app) }
  assert.deepEqual(changes(spa(portal)), ["Other platforms"])
  assert.deepEqual(changes(spa(msp)), [])
  const roleCase = good()
  roleCase.appRoles.push({ value: "partner.admin", allowedMemberTypes: ["User"], isEnabled: true })
  assert.equal(run(roleCase).rows.find(row => row.name === "App role spelling").status, "Hint")
  const slash = good()
  slash.web.redirectUris.push(uri + "/")
  assert.deepEqual(changes(run(slash)), [])
  slash.web.redirectUris.shift()
  assert.ok(changes(run(slash)).includes("Web redirect"))
  assert.match(run({ ...good(), tags: ["eyJhbGciOi.example"] }).warning, /Possible secret/)
})

test("MSP needs exactly one acct on the access token, regardless of ID token claims", () => {
  for (const accessToken of [undefined, [], [{ name: "acct" }, { name: "acct" }]]) {
    const m = good()
    m.optionalClaims = { idToken: [{ name: "acct" }], accessToken }
    assert.deepEqual(changes(run(m)), ["acct"])
  }
})
