import { test } from "node:test"
import assert from "node:assert/strict"
import { checkManifest, manifestLimit, oversized, roles, graphScopes, summarize } from "./manifest.ts"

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
const names = (result, level) => result.rows.filter(row => row.level === level).map(row => row.name)
const blocks = result => names(result, "blocks")
const row = (result, level, name) => result.rows.find(item => item.level === level && item.name === name)
const headline = (result, app = msp) => summarize(result, app.key).headline


test("configured apps match, nothing is grouped, headline says so", () => {
  for (const app of [msp, portal, partner]) {
    const result = run(app === partner ? { appId: clientId } : good(app), app)
    assert.equal(result.error, undefined)
    for (const level of ["blocks", "staff", "recommended"]) assert.deepEqual(names(result, level), [], app.key + level)
    assert.ok(names(result, "separate").length)
    assert.equal(headline(result, app), (app === partner ? "Nothing blocks access" : "Nothing blocks sign-in") + " · No recommendations")
  }
  for (const version of [null, 1]) {
    const m = good()
    m.api.requestedAccessTokenVersion = version
    assert.deepEqual(blocks(run(m)), [])
  }
  assert.match(JSON.stringify(run(good(portal), { ...portal, clientId: null })), /No client ID saved/)
  assert.match(JSON.stringify(checkManifest(JSON.stringify(good()), msp, [])), /Console address unavailable/)
})

// Every rule that makes sign-in fail, each with the code that refuses it:
// auth.ts, CustomerToken.cs, IdentityAccessService.cs, customer-auth.ts and the Entra behaviour the guides cite.
const second = "https://console.example.test:8443/api/customer-auth/callback/customer"
for (const [app, name, mutate] of [
  [msp, "Application ID", m => m.appId = scope],
  [msp, "Account type", m => m.signInAudience = "PersonalMicrosoftAccount"],
  [msp, "Account type", m => delete m.signInAudience],
  [msp, "Application ID URI", m => m.identifierUris = ["api://" + scope]],
  [msp, "access_as_user", m => m.api.oauth2PermissionScopes[0].isEnabled = false],
  [msp, "access_as_user", m => m.api.oauth2PermissionScopes[0].id = "invalid"],
  [msp, "access_as_user", m => m.api.oauth2PermissionScopes = []],
  [msp, "access_as_user", m => m.api.oauth2PermissionScopes.push({ ...m.api.oauth2PermissionScopes[0], id: clientId })],
  [msp, "My APIs · access_as_user", m => m.requiredResourceAccess[1].resourceAccess[0].id = clientId],
  [msp, "My APIs · access_as_user", m => m.requiredResourceAccess.pop()],
  [msp, "Access token version", m => m.api.requestedAccessTokenVersion = 3],
  [msp, uri, m => m.web.redirectUris = []],
  [msp, uri, m => { m.web.redirectUris = []; m.spa = { redirectUris: [uri] } }],
  [msp, uri, m => m.web.redirectUris = [uri + "/"]],
  [msp, "Partner.Admin", m => m.appRoles[0].value = "partner.Admin"],
  [msp, "Partner.Admin", m => m.appRoles[0].isEnabled = false],
  [msp, "Partner.Admin", m => m.appRoles[0].allowedMemberTypes = ["Application"]],
  [msp, "Partner.Admin", m => m.appRoles.push({ ...m.appRoles[0] })],
  [portal, "Application ID", m => m.appId = scope],
  [portal, "Account type", m => m.signInAudience = "AzureADMyOrg"],
  [portal, "Account type", m => m.signInAudience = "PersonalMicrosoftAccount"],
  [portal, "Application ID URI", m => m.identifierUris = []],
  [portal, "access_as_user", m => m.api.oauth2PermissionScopes[0].isEnabled = false],
  [portal, "Access token version", m => m.api.requestedAccessTokenVersion = 1],
  [portal, "Access token version", m => delete m.api.requestedAccessTokenVersion],
  [portal, "acct", m => m.optionalClaims.accessToken = m.optionalClaims.accessToken.filter(c => c.name !== "acct")],
  [portal, "amr", m => m.optionalClaims.accessToken = m.optionalClaims.accessToken.filter(c => c.name !== "amr")],
  [portal, "acct", m => m.optionalClaims = { idToken: [{ name: "acct" }, { name: "amr" }] }],
  [portal, "No idtyp claim", m => m.optionalClaims.accessToken.push({ name: "idtyp" })],
  [portal, uri, m => m.web.redirectUris = [uri.replace("https", "http")]],
  [portal, "My APIs · access_as_user", m => m.requiredResourceAccess.pop()],
  [partner, "Application ID", m => m.appId = scope],
]) test("blocks sign-in: " + name + " (" + (app === portal ? "Customer Portal" : app === msp ? "MSP" : "Partner Center") + ")", () => {
  const m = app === partner ? { appId: clientId } : good(app)
  mutate(m)
  const result = run(m, app)
  assert.ok(blocks(result).includes(name), JSON.stringify(blocks(result)))
  for (const level of ["recommended", "staff", "matches"]) assert.ok(!names(result, level).includes(name), level)
  const summary = summarize(result, app.key)
  assert.match(summary.headline, /^\d+ settings? blocks? (sign-in|access)/)
  assert.equal(summary.groups[0].level, "blocks")
  assert.ok(row(result, "blocks", name).detail.length > 20)
})

test("blocks: Partner Center billing entry of the wrong type", () => {
  const item = { id: "7c3e1994-38ff-4412-a99b-9369f6bb7706", type: "Scope" }
  const m = { appId: clientId, requiredResourceAccess: [{ resourceAppId: graph, resourceAccess: [item] }] }
  assert.deepEqual(blocks(run(m, partner)), ["PartnerBilling.Read.All"])
  assert.match(headline(run(m, partner), partner), /^1 setting blocks access/)
  item.type = "Role"
  assert.deepEqual(blocks(run(m, partner)), [])
})

// Works today: each of these stays out of group 1, whatever else is set.
for (const [app, name, mutate] of [
  [msp, "Implicit grant", m => m.web.implicitGrantSettings.enableIdTokenIssuance = true],
  [msp, "Implicit grant", m => m.web.implicitGrantSettings.enableAccessTokenIssuance = true],
  [msp, "Public client flows", m => m.isFallbackPublicClient = true],
  [msp, "Who can consent to access_as_user", m => m.api.oauth2PermissionScopes[0].type = "User"],
  [msp, "OpenID Connect permissions", m => m.requiredResourceAccess[0].resourceAccess = []],
  [msp, "OpenID Connect permissions", m => m.requiredResourceAccess[0].resourceAccess[0].type = "Role"],
  [msp, "OpenID Connect permissions", m => m.requiredResourceAccess.shift()],
  [msp, "Partner.DeviceOperator", m => m.appRoles.pop()],
  [msp, "Partner.DeviceOperator", m => m.appRoles.at(-1).isEnabled = false],
  [msp, "App role member types", m => m.appRoles.at(-1).allowedMemberTypes.push("Application")],
  [msp, "Customer app roles", m => m.appRoles.push({ value: "Customer.Viewer", allowedMemberTypes: ["User"], isEnabled: true })],
  [msp, "Account type", m => m.signInAudience = "AzureADMultipleOrgs"],
  [msp, "Additional address", m => m.web.redirectUris.push(uri.replace("https", "http"))],
  [msp, "Additional address", m => m.web.redirectUris.push(uri.replace("console", "*"))],
  [msp, "Additional address", m => m.web.redirectUris.push(uri + "/")],
  [msp, "Additional address", m => m.web.redirectUris.push("https://other.example.test/app")],
  [msp, "SPA and mobile addresses", m => m.spa = { redirectUris: ["https://other.example.test"] }],
  [msp, "User.Read", m => m.requiredResourceAccess[0].resourceAccess.push({ id: "e1fe6dd8-ba31-4d61-89e7-88639da4683d", type: "Scope" })],
  [msp, "Extra permissions", m => m.requiredResourceAccess[0].resourceAccess.push({ id: clientId, type: "Role" })],
  [portal, "OpenID Connect permissions", m => m.requiredResourceAccess[0].resourceAccess = []],
  [portal, "email", m => m.optionalClaims.accessToken = m.optionalClaims.accessToken.filter(c => c.name !== "email")],
  [portal, "Account type", m => m.signInAudience = "AzureADandPersonalMicrosoftAccount"],
  [portal, "Implicit grant", m => m.web.implicitGrantSettings.enableIdTokenIssuance = true],
  [portal, "Public client flows", m => m.isFallbackPublicClient = true],
  [portal, "SPA and mobile addresses", m => m.publicClient = { redirectUris: ["https://other.example.test"] }],
  [portal, "Who can consent to access_as_user", m => m.api.oauth2PermissionScopes[0].type = "User"],
  [portal, "Extra permissions", m => m.requiredResourceAccess[0].resourceAccess.push({ id: clientId, type: "Scope" })],
  [portal, "Extra permissions", m => m.requiredResourceAccess[0].resourceAccess.push({ id: clientId, type: "Role" })],
  [portal, "Additional address", m => m.web.redirectUris.push("https://other.example.test/app")],
  [partner, "Extra permissions", m => m.requiredResourceAccess = [{ resourceAppId: graph, resourceAccess: [{ id: clientId, type: "Role" }] }]],
]) test("recommended only: " + name + " (" + (app === portal ? "Customer Portal" : app === msp ? "MSP" : "Partner Center") + ")", () => {
  const m = app === partner ? { appId: clientId } : good(app)
  mutate(m)
  const result = run(m, app)
  assert.deepEqual(blocks(result), [])
  assert.deepEqual(names(result, "staff"), [])
  assert.ok(names(result, "recommended").includes(name), JSON.stringify(names(result, "recommended")))
  assert.match(headline(result, app), /^Nothing blocks (sign-in|access) · \d+ recommendations?$/)
})

test("real MSP installation where every sign-in works: nothing blocks, five recommendations", () => {
  const m = good()
  m.appRoles.push(...["Customer.Viewer", "Customer.Admin"].map(value => ({ value, allowedMemberTypes: ["User"], isEnabled: true })))
  m.web.redirectUris.push(uri.replace("https", "http"))
  m.web.implicitGrantSettings.enableIdTokenIssuance = true
  m.api.oauth2PermissionScopes[0].type = "User"
  m.requiredResourceAccess[0].resourceAccess = []
  const result = run(m)
  assert.deepEqual(blocks(result), [])
  assert.deepEqual(names(result, "recommended").sort(), ["Additional address", "Customer app roles", "Implicit grant",
    "OpenID Connect permissions", "Who can consent to access_as_user"])
  assert.equal(headline(result), "Nothing blocks sign-in · 5 recommendations")
  assert.match(row(result, "recommended", "OpenID Connect permissions").detail, /openid, profile, email, offline_access.*no fault.*consent once/)
  assert.match(row(result, "recommended", "Customer app roles").detail, /no longer used/)
  assert.doesNotMatch(row(result, "recommended", "Customer app roles").detail, /\bAdd\b/)
})

test("real Customer Portal installation: four OpenID Connect permissions are one recommendation", () => {
  const m = good(portal)
  m.requiredResourceAccess[0].resourceAccess = []
  const result = run(m, portal)
  assert.deepEqual(blocks(result), [])
  assert.deepEqual(names(result, "recommended"), ["OpenID Connect permissions"])
  assert.equal(headline(result, portal), "Nothing blocks sign-in · 1 recommendation")
  const summary = summarize(result, portal.key)
  assert.deepEqual(summary.groups.map(group => group.level), ["recommended"])
})

test("the staff check stands alone and says what happens without acct", () => {
  for (const accessToken of [undefined, [], [{ name: "acct" }, { name: "acct" }]]) {
    const m = good()
    m.optionalClaims = { idToken: [{ name: "acct" }], accessToken }
    const result = run(m)
    assert.deepEqual(blocks(result), [])
    assert.deepEqual(names(result, "staff"), ["acct"])
    assert.equal(headline(result), "Staff check: acct claim missing · No recommendations")
    const [group] = summarize(result, msp.key).groups
    assert.equal(group.title, "Staff check")
    assert.match(group.intro, /refused without it/)
    assert.match(group.rows[0].detail, /Token configuration > Add optional claim, select Access, choose acct and select Add\. Then sign out of STYRIMP and sign in again/)
  }
  const both = good()
  both.optionalClaims = { accessToken: [] }
  both.appRoles = []
  assert.match(headline(run(both)), /^1 setting blocks sign-in · acct claim missing/)
  assert.deepEqual(summarize(run(both), msp.key).groups.map(group => group.level), ["blocks", "staff", "recommended"])
  // The customer app has no staff check: its acct belongs to group 1.
  const customerClaims = good(portal)
  customerClaims.optionalClaims.accessToken = []
  assert.deepEqual(names(run(customerClaims, portal), "staff"), [])
})

test("a missing callback is never softened, an additional address never looks like one", () => {
  for (const address of [uri + "/", uri.replace("https", "http"), uri.replace("console", "*"), uri.replace(":8443", ""), uri + "x"]) {
    const m = good()
    m.web.redirectUris = [address]
    const result = run(m)
    assert.deepEqual(blocks(result), [uri])
    assert.match(row(result, "blocks", uri).detail, /Required callback address is missing/)
    assert.deepEqual(names(result, "recommended"), ["Additional address"])
    assert.doesNotMatch(row(result, "recommended", "Additional address").detail, /missing|required callback address/i)
    assert.match(headline(result), /^1 setting blocks sign-in · 1 recommendation$/)
  }
  const similar = good()
  similar.web.redirectUris = [uri + "/"]
  assert.match(row(run(similar), "blocks", uri).detail, /similar address is listed.*does not count/)
  const present = good()
  present.web.redirectUris.push(uri + "/", uri.replace("https", "http"), "https://other.example.test/app")
  const result = run(present)
  assert.deepEqual(blocks(result), [])
  assert.equal(names(result, "recommended").length, 3)
  assert.ok(names(result, "matches").includes(uri))
  const wrongPlatform = good()
  wrongPlatform.web.redirectUris = []
  wrongPlatform.spa = { redirectUris: [uri] }
  assert.match(row(run(wrongPlatform), "blocks", uri).detail, /another platform/)
  for (const redirects of [[uri, second]]) {
    const m = good()
    assert.deepEqual(checkManifest(JSON.stringify(m), msp, redirects).rows.filter(item => item.level === "blocks").map(item => item.name), [second])
  }
})

test("the customer app keeps extra permissions strict and first", () => {
  const m = good(portal)
  m.requiredResourceAccess[0].resourceAccess.push({ id: clientId, type: "Role" })
  m.requiredResourceAccess[0].resourceAccess.splice(0, 1)
  m.web.implicitGrantSettings.enableIdTokenIssuance = true
  const summary = summarize(run(m, portal), portal.key)
  const [group] = summary.groups
  assert.equal(group.level, "recommended")
  assert.equal(group.rows[0].name, "Extra permissions")
  assert.ok(group.rows[0].first)
  assert.match(group.rows[0].detail, /^1 not used by STYRIMP, 1 of them not delegated\. Review these first.*every customer directory/)
  assert.ok(!group.rows[0].detail.includes(clientId))
})

test("retired roles are never asked for", () => {
  for (const app of [msp, portal, partner]) {
    const result = run({ appId: clientId }, app)
    for (const item of result.rows) assert.doesNotMatch(item.name + " " + item.detail, /(add|create|assign)[^.]*(Customer\.|guest)/i)
  }
  assert.deepEqual(roles, ["Partner.Admin", "Partner.DeviceOperator"])
  assert.deepEqual(blocks(run({ ...good(), appRoles: [] })), ["Partner.Admin"])
  assert.deepEqual(names(run({ ...good(), appRoles: [] }), "recommended"), ["Partner.DeviceOperator"])
})

test("results are named, counted and ordered by group", () => {
  const m = good()
  m.api.oauth2PermissionScopes[0].isEnabled = false
  m.web.implicitGrantSettings.enableIdTokenIssuance = true
  m.optionalClaims = null
  const summary = summarize(run(m), msp.key)
  assert.deepEqual(summary.groups.map(group => [group.title, group.rows.length]), [["Blocks sign-in", 1], ["Staff check", 1], ["Recommended", 1]])
  assert.equal(summary.headline, "1 setting blocks sign-in · acct claim missing · 1 recommendation")
  assert.ok(summary.matches.length && summary.separate.length)
})

test("old formats, invalid JSON, nested and oversized input", () => {
  for (const key of ["replyUrlsWithType", "accessTokenAcceptedVersion", "oauth2Permissions"])
    assert.match(run({ [key]: null }).error, /Azure AD Graph.*Microsoft Graph/)
  for (const text of ["{", "null", "[]", "{}", '"x"']) assert.ok(checkManifest(text, msp, []).error)
  assert.equal(checkManifest("é".repeat(manifestLimit), msp, []).error, oversized)
  assert.ok(checkManifest('{"nested":' + "[".repeat(20000) + "]".repeat(20000) + "}", msp, []).error)
  assert.ok(blocks(run({ appId: null, api: [], web: 1, appRoles: [null], requiredResourceAccess: [0] })).length)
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

