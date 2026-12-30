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
    assert.equal(headline(result, app), (app === partner ? "Nothing in this manifest blocks access" : "Nothing in this manifest blocks sign-in") + " · No recommendations")
  }
  for (const version of [null, 1]) {
    const m = good()
    m.api.requestedAccessTokenVersion = version
    assert.deepEqual(blocks(run(m)), [])
  }
  const noId = run(good(portal), { ...portal, clientId: null })
  assert.match(JSON.stringify(noId), /No client ID is saved.*Customer sign-in stays off until the app is saved/)
  assert.deepEqual(noId.incomplete, ["client ID could not be compared"])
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
  [msp, "Account type", m => m.signInAudience = "AzureADandPersonalMicrosoftAccount"],
  [msp, "Groups as roles", m => { m.groupMembershipClaims = "ApplicationGroup"; m.optionalClaims.accessToken.push({ name: "groups", additionalProperties: ["emit_as_roles"] }) }],
  [msp, "Access token version", m => m.api.requestedAccessTokenVersion = 3],
  [msp, uri, m => m.web.redirectUris = []],
  [msp, uri, m => { m.web.redirectUris = []; m.spa = { redirectUris: [uri] } }],
  [msp, uri, m => m.web.redirectUris = [uri + "/"]],
  [msp, "Partner.Admin", m => m.appRoles[0].value = "partner.Admin"],
  [msp, "Partner.Admin", m => m.appRoles.push({ ...m.appRoles[0] })],
  [msp, "Partner.Admin", m => m.appRoles[0].allowedMemberTypes = ["Application"]],
  [msp, "Staff roles", m => m.appRoles.forEach(role => role.allowedMemberTypes = ["Application"])],
  [msp, "Staff roles", m => m.appRoles = []],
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
  [portal, "acct", m => m.optionalClaims.accessToken.push({ name: "acct" })],
  [portal, "No idtyp in user tokens", m => m.optionalClaims.accessToken.push({ name: "idtyp", additionalProperties: ["include_user_token"] })],
  [portal, "Account type", m => m.signInAudience = "AzureADandPersonalMicrosoftAccount"],
  [portal, uri, m => m.web.redirectUris = [uri.replace("https", "http")]],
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

test("Partner Center sign-in settings are for owner review only, including those from App management", () => {
  const m = {
    appId: clientId, web: { redirectUris: [uri], implicitGrantSettings: { enableIdTokenIssuance: true } },
    spa: { redirectUris: [second] }, isFallbackPublicClient: true, identifierUris: ["api://" + clientId],
  }
  const result = checkManifest(JSON.stringify(m), partner, [])
  assert.deepEqual(names(result, "recommended"), ["Web redirects", "SPA and mobile addresses", "Implicit grant", "Public client flows", "Exposed API"])
  assert.deepEqual(summarize(result, partner.key).groups.map(group => group.level), ["recommended"])
  for (const item of result.rows.filter(item => item.level === "recommended"))
    assert.match(item.detail, /client credentials.*App management.*owner/)
  assert.ok(!JSON.stringify(result).includes("example.test"))

  const other = run({ appId: clientId, publicClient: { redirectUris: [uri] },
    web: { implicitGrantSettings: { enableAccessTokenIssuance: true } },
    api: { oauth2PermissionScopes: [{ id: scope, isEnabled: true }] } }, partner)
  assert.deepEqual(names(other, "recommended"), ["SPA and mobile addresses", "Implicit grant", "Exposed API"])
  assert.deepEqual(blocks(other), [])
})

test("Partner Center ignores empty platforms, disabled flows and API defaults", () => {
  const result = run({ appId: clientId, web: { redirectUris: [], implicitGrantSettings: {
    enableIdTokenIssuance: false, enableAccessTokenIssuance: false } },
    spa: { redirectUris: [] }, publicClient: { redirectUris: [] }, isFallbackPublicClient: false,
    identifierUris: [], api: { requestedAccessTokenVersion: 2, oauth2PermissionScopes: [] } }, partner)
  assert.deepEqual(summarize(result, partner.key).groups, [])
})

test("the Partner Center billing entry of the wrong type affects Azure usage and invoice import only", () => {
  const item = { id: "7c3e1994-38ff-4412-a99b-9369f6bb7706", type: "Scope" }
  const m = { appId: clientId, requiredResourceAccess: [{ resourceAppId: graph, resourceAccess: [item] }] }
  const result = run(m, partner)
  assert.deepEqual(blocks(result), [])
  assert.deepEqual(names(result, "recommended"), ["PartnerBilling.Read.All"])
  assert.match(row(result, "recommended", "PartnerBilling.Read.All").detail, /Only Azure usage and the Microsoft invoice import are affected.*licenses and devices keep working/)
  assert.equal(headline(result, partner), "Nothing in this manifest blocks access · 1 recommendation")
  item.type = "Role"
  assert.deepEqual(names(run(m, partner), "recommended"), [])
})

test("Partner Center reports delegated Graph scopes even alongside the billing application role", () => {
  const grant = { id: "7c3e1994-38ff-4412-a99b-9369f6bb7706", type: "Role" }
  const delegated = ["e1fe6dd8-ba31-4d61-89e7-88639da4683d", graphScopes.openid,
    "8804798e-5934-4e30-8ce3-ef88257cecd4"].map(id => ({ id, type: "Scope" }))
  const check = resourceAccess => run({ appId: clientId, requiredResourceAccess: [{ resourceAppId: graph, resourceAccess }] }, partner)
  const result = check([grant, ...delegated])
  assert.deepEqual(blocks(result), [])
  assert.ok(names(result, "matches").includes("PartnerBilling.Read.All"))
  assert.deepEqual(names(result, "recommended"), ["Extra permissions"])
  assert.match(row(result, "recommended", "Extra permissions").detail, /^3 not used by STYRIMP.*Delegated PartnerBilling.Read.All/)
  const alone = check([delegated[2]])
  assert.deepEqual(blocks(alone), [])
  assert.deepEqual(names(alone, "recommended"), ["PartnerBilling.Read.All"])
})

// Works today: each of these stays out of group 1, whatever else is set.
for (const [app, name, mutate] of [
  [msp, "My APIs · access_as_user", m => m.requiredResourceAccess[1].resourceAccess[0].id = clientId],
  [msp, "My APIs · access_as_user", m => m.requiredResourceAccess.pop()],
  [portal, "My APIs · access_as_user", m => m.requiredResourceAccess.pop()],
  [msp, "Partner.Admin", m => m.appRoles[0].isEnabled = false],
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
  [portal, "Implicit grant", m => m.web.implicitGrantSettings.enableIdTokenIssuance = true],
  [portal, "Public client flows", m => m.isFallbackPublicClient = true],
  [portal, "SPA and mobile addresses", m => m.publicClient = { redirectUris: ["https://other.example.test"] }],
  [portal, "Who can consent to access_as_user", m => m.api.oauth2PermissionScopes[0].type = "User"],
  [portal, "Additional address", m => m.web.redirectUris.push("https://other.example.test/app")],
  [partner, "Extra permissions", m => m.requiredResourceAccess = [{ resourceAppId: graph, resourceAccess: [{ id: clientId, type: "Role" }] }]],
]) test("recommended only: " + name + " (" + (app === portal ? "Customer Portal" : app === msp ? "MSP" : "Partner Center") + ")", () => {
  const m = app === partner ? { appId: clientId } : good(app)
  mutate(m)
  const result = run(m, app)
  assert.deepEqual(blocks(result), [])
  assert.deepEqual(names(result, "staff"), [])
  assert.ok(names(result, "recommended").includes(name), JSON.stringify(names(result, "recommended")))
  assert.match(headline(result, app), /^Nothing in this manifest blocks (sign-in|access)( · (consent|assignments) not checked)* · \d+ recommendations?$/)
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
  assert.equal(headline(result), "Nothing in this manifest blocks sign-in · 5 recommendations")
  assert.match(row(result, "recommended", "OpenID Connect permissions").detail, /openid, profile, email, offline_access.*no fault.*needs openid, profile and offline_access\. email is optional.*predictable.*once/)
  assert.match(row(result, "recommended", "Customer app roles").detail, /no longer used/)
  assert.doesNotMatch(row(result, "recommended", "Customer app roles").detail, /\bAdd\b/)
})

test("real Customer Portal installation: four OpenID Connect permissions are one recommendation", () => {
  const m = good(portal)
  m.requiredResourceAccess[0].resourceAccess = []
  const result = run(m, portal)
  assert.deepEqual(blocks(result), [])
  assert.deepEqual(names(result, "recommended"), ["OpenID Connect permissions"])
  assert.equal(headline(result, portal), "Nothing in this manifest blocks sign-in · 1 recommendation")
  const summary = summarize(result, portal.key)
  assert.deepEqual(summary.groups.map(group => group.level), ["recommended"])
})

test("the staff check stands alone and says what happens without acct", () => {
  for (const accessToken of [undefined, [], [{ name: "acct" }, { name: "acct" }]]) {
    const m = good()
    m.optionalClaims = { idToken: [{ name: "acct" }], accessToken }
    const result = run(m)
    assert.deepEqual(blocks(result), [])
    const twice = Array.isArray(accessToken) && accessToken.length === 2
    assert.deepEqual(names(result, "staff"), [twice ? "acct claim listed twice" : "acct claim missing"])
    assert.equal(headline(result), "Staff check: " + names(result, "staff")[0] + " · No recommendations")
    const [group] = summarize(result, msp.key).groups
    assert.equal(group.title, "Staff check")
    assert.match(group.intro, /refused without it/)
    assert.match(group.rows[0].detail, twice ? /exactly one acct.*Remove the duplicate/ : /Staff sign-in is refused without it\. Open Token configuration > Add optional claim, select Access, choose acct and select Add\. Then sign out of STYRIMP and sign in again/)
  }
  const both = good()
  both.optionalClaims = { accessToken: [] }
  both.appRoles = []
  assert.match(headline(run(both)), /^1 setting blocks sign-in · acct claim missing/)
  assert.deepEqual(summarize(run(both), msp.key).groups.map(group => group.level), ["blocks", "staff"])
  assert.deepEqual(blocks(run(both)), ["Staff roles"])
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

test("extra permissions of the customer app have a level of their own, in the headline", () => {
  for (const type of ["Role", "Scope"]) {
    const m = good(portal)
    m.requiredResourceAccess[0].resourceAccess.push({ id: clientId, type })
    m.web.implicitGrantSettings.enableIdTokenIssuance = true
    const result = run(m, portal)
    assert.deepEqual(blocks(result), [])
    assert.deepEqual(names(result, "review"), ["Extra permissions"])
    assert.ok(!names(result, "recommended").includes("Extra permissions"))
    const summary = summarize(result, portal.key)
    assert.deepEqual(summary.groups.map(group => group.level), ["review", "recommended"])
    assert.equal(summary.headline, "Nothing in this manifest blocks sign-in · 1 item to review first · 1 recommendation")
    const detail = summary.groups[0].rows[0].detail
    assert.match(detail, /^1 not used by STYRIMP/)
    assert.match(detail, /every customer administrator who consents grants everything this app lists/i)
    assert.match(detail, /does not revoke a grant already given.*each customer directory/)
    assert.ok(!detail.includes(clientId))
  }
  // Only this app's own access_as_user scope is expected. Another scope of the same app, or a wrong scope ID, is extra.
  const own = good(portal)
  own.requiredResourceAccess[1].resourceAccess.push({ id: clientId, type: "Scope" })
  assert.match(row(run(own, portal), "review", "Extra permissions").detail, /^1 not used/)
  const wrong = good(portal)
  wrong.requiredResourceAccess[1].resourceAccess[0].id = clientId
  assert.deepEqual(names(run(wrong, portal), "review"), ["Extra permissions"])
  assert.deepEqual(names(run(good(portal), portal), "review"), [])
})

test("retired roles are never asked for", () => {
  for (const app of [msp, portal, partner]) {
    const result = run({ appId: clientId }, app)
    for (const item of result.rows) assert.doesNotMatch(item.name + " " + item.detail, /(add|create|assign)[^.]*(Customer\.|guest)/i)
  }
  assert.deepEqual(roles, ["Partner.Admin", "Partner.DeviceOperator"])
  assert.deepEqual(blocks(run({ ...good(), appRoles: [] })), ["Staff roles"])
  const adminOnly = good()
  adminOnly.appRoles = adminOnly.appRoles.slice(1)
  assert.deepEqual(blocks(run(adminOnly)), ["Partner.Admin"])
  assert.deepEqual(names(run(adminOnly), "recommended"), [])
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

test("role spelling, nested secrets and lookalike secrets in lists", () => {
  const roleCase = good()
  roleCase.appRoles.push({ value: "partner.admin", allowedMemberTypes: ["User"], isEnabled: true })
  assert.ok(names(run(roleCase), "recommended").includes("App role spelling"))
  assert.deepEqual(blocks(run(roleCase)), [])
  assert.match(run({ ...good(), tags: ["eyJhbGciOi.example"] }).warning, /Possible secret/)
})

test("claims that look similar but do not change tokens stay quiet", () => {
  const plain = good(portal)
  plain.optionalClaims.accessToken.push({ name: "idtyp", additionalProperties: [] })
  assert.deepEqual(blocks(run(plain, portal)), [])
  assert.ok(names(run(plain, portal), "matches").includes("No idtyp in user tokens"))
  // MspAppTrial.IsAudience accepts the bare client ID for both active and trial apps.
  for (const version of [null, 1, 2]) {
    const staff = good()
    staff.api.requestedAccessTokenVersion = version
    staff.optionalClaims.accessToken.push({ name: "aud", additionalProperties: ["use_guid"] })
    assert.deepEqual(blocks(run(staff)), [])
  }
  const noGroups = good()
  noGroups.optionalClaims.accessToken.push({ name: "groups", additionalProperties: ["emit_as_roles"] })
  assert.deepEqual(blocks(run(noGroups)), [])
  noGroups.groupMembershipClaims = "None"
  assert.deepEqual(blocks(run(noGroups)), [])
})

test("without the expected callback addresses no address finding appears and the result is incomplete", () => {
  const m = good()
  m.web.redirectUris = [uri, uri + "/", "https://other.example.test/app"]
  m.spa = { redirectUris: ["https://other.example.test"] }
  for (const addresses of [[], undefined]) {
    const result = checkManifest(JSON.stringify(m), msp, addresses ?? [])
    assert.deepEqual(result.incomplete, ["callback addresses not checked"])
    assert.deepEqual(blocks(result), [])
    assert.ok(!names(result, "recommended").includes("Additional address"))
    assert.ok(!JSON.stringify(result.rows).includes("not use"))
    assert.match(row(result, "separate", "Web redirects").detail, /were not checked/)
    assert.equal(headline(result), "Incomplete check · callback addresses not checked · 1 recommendation")
  }
  const broken = good()
  broken.api.oauth2PermissionScopes[0].isEnabled = false
  const result = checkManifest(JSON.stringify(broken), msp, [])
  assert.equal(headline(result), "1 setting blocks sign-in · callback addresses not checked · No recommendations")
  assert.equal(run(good()).incomplete, undefined)
  assert.equal(checkManifest(JSON.stringify({ appId: clientId }), partner, []).incomplete, undefined)
})

const azureAdGraph = "00000002-0000-0000-c000-000000000000"
const invite = "63dd7cd9-b489-4adf-a28c-ac38b9a0f962"
const unusedWording = /Review them with the app’s owner instead of removing them at once\. Removing an entry does not revoke consent already granted/

test("MSP: unused delegated permissions are reviewed with the owner, never plainly removed", () => {
  const m = good()
  m.requiredResourceAccess[0].resourceAccess.push({ id: "e1fe6dd8-ba31-4d61-89e7-88639da4683d", type: "Scope" }, { id: invite, type: "Scope" })
  m.requiredResourceAccess.push({ resourceAppId: azureAdGraph, resourceAccess: [{ id: scope, type: "Scope" }] },
    { resourceAppId: "44444444-4444-4444-4444-444444444444", resourceAccess: [{ id: scope, type: "Scope" }] })
  const result = run(m)
  assert.deepEqual(blocks(result), [])
  assert.deepEqual(names(result, "recommended").sort(), ["Extra permissions", "User.Read"])
  const extra = row(result, "recommended", "Extra permissions").detail
  assert.match(extra, /^3 not used by STYRIMP\. They include User\.Invite\.All\. Entries for other APIs, such as the Partner Center user_impersonation permissions, are not used by sign-in either\./)
  assert.match(extra, unusedWording)
  assert.match(row(result, "recommended", "User.Read").detail, /Review it with the app’s owner instead of removing it at once\. Removing the entry does not revoke consent already granted/)
  assert.equal(headline(result), "Nothing in this manifest blocks sign-in · 2 recommendations")
  assert.ok(!JSON.stringify(result.rows).includes("44444444"))
})

test("Customer Portal: User.Invite.All is a permission to review before consent, User.Read only a recommendation", () => {
  const m = good(portal)
  m.requiredResourceAccess[0].resourceAccess.push({ id: invite, type: "Scope" })
  const result = run(m, portal)
  assert.deepEqual(names(result, "review"), ["Extra permissions"])
  assert.match(row(result, "review", "Extra permissions").detail, /They include User\.Invite\.All\..*does not revoke a grant already given/)
  const read = good(portal)
  read.requiredResourceAccess[0].resourceAccess.push({ id: "e1fe6dd8-ba31-4d61-89e7-88639da4683d", type: "Scope" })
  assert.deepEqual(names(run(read, portal), "review"), [])
  assert.deepEqual(names(run(read, portal), "recommended"), ["User.Read"])
})

test("Partner Center: entries from App management are no finding, in no colour, and are not turned into Graph advice", () => {
  const m = { appId: clientId, requiredResourceAccess: [
    { resourceAppId: azureAdGraph, resourceAccess: [{ id: scope, type: "Scope" }, { id: clientId, type: "Role" }] },
    { resourceAppId: "44444444-4444-4444-4444-444444444444", resourceAccess: [{ id: scope, type: "Scope" }] },
    { resourceAppId: graph, resourceAccess: [{ id: "7c3e1994-38ff-4412-a99b-9369f6bb7706", type: "Role" }] },
  ] }
  const result = run(m, partner)
  for (const level of ["blocks", "staff", "review", "recommended"]) assert.deepEqual(names(result, level), [], level)
  assert.equal(headline(result, partner), "Nothing in this manifest blocks access · No recommendations")
  const note = row(result, "separate", "Legacy Azure AD Graph entries").detail
  assert.match(note, /legacy Azure AD Graph.*usually come with the web app from App management.*do not replace them with Microsoft Graph permissions/)
  // Only the legacy resource is described by origin. Any other API is unknown and goes back to the owner.
  const unknown = row(result, "separate", "Entries for other APIs").detail
  assert.match(unknown, /origin is not known.*Ask the app’s owner/)
  assert.doesNotMatch(unknown, /App management/)
  assert.doesNotMatch(JSON.stringify(result.rows), /Directory\.|Add .* Microsoft Graph > Delegated/)
  // A Graph entry that nothing uses stays an ordinary recommendation.
  m.requiredResourceAccess[2].resourceAccess.push({ id: clientId, type: "Role" })
  assert.deepEqual(names(run(m, partner), "recommended"), ["Extra permissions"])
})

test("billing wording covers Azure usage and the invoice import, never Azure costs alone", () => {
  const absent = run({ appId: clientId }, partner)
  assert.match(row(absent, "separate", "Azure usage and invoices").detail, /Azure usage or the Microsoft invoice import/)
  for (const result of [absent, run({ appId: clientId, requiredResourceAccess: [{ resourceAppId: graph, resourceAccess: [{ id: "7c3e1994-38ff-4412-a99b-9369f6bb7706", type: "Scope" }] }] }, partner)])
    assert.doesNotMatch(JSON.stringify(result.rows), /Azure costs/)
})

test("customer sign-in needs acct too, and no text claims a permission for a guest reader", () => {
  const m = good(portal)
  m.optionalClaims.accessToken = []
  assert.match(row(run(m, portal), "blocks", "acct").detail, /^Missing\. Customer sign-in needs acct too/)
  for (const app of [msp, portal, partner]) {
    const bare = run(app === partner ? { appId: clientId } : { appId: clientId, signInAudience: "AzureADandPersonalMicrosoftAccount" }, app)
    const text = JSON.stringify(bare.rows) + JSON.stringify(summarize(bare, app.key))
    assert.doesNotMatch(text, /guest[^."]*permission|permission[^."]*guest|User\.Read\.All|Add (a )?guest/i)
  }
})

// One rule for the whole class of mistake: a result that is incomplete or that depends on consent or assignments
// never starts with an unconditional all-clear. It says what was not checked.
const noClientId = app => ({ ...app, clientId: null })
const states = [
  ["callback addresses unavailable", msp, good(), [], /callback addresses not checked/],
  ["callback addresses unavailable (customer)", portal, good(portal), [], /callback addresses not checked/],
  ["no saved client ID (customer)", noClientId(portal), good(portal), [uri], /client ID could not be compared/],
  ["no saved client ID (MSP)", noClientId(msp), good(), [uri], /client ID could not be compared/],
  ["no saved client ID (Partner Center)", noClientId(partner), { appId: clientId }, [uri], /client ID could not be compared/],
  ["access_as_user not in the delegated list (MSP)", msp, (() => { const m = good(); m.requiredResourceAccess.pop(); return m })(), [uri], /consent not checked/],
  ["access_as_user not in the delegated list (customer)", portal, (() => { const m = good(portal); m.requiredResourceAccess.pop(); return m })(), [uri], /consent not checked/],
  ["Partner.Admin disabled", msp, (() => { const m = good(); m.appRoles[0].isEnabled = false; return m })(), [uri], /assignments not checked/],
  ["everything at once", noClientId(msp), (() => { const m = good(); m.requiredResourceAccess.pop(); m.appRoles[0].isEnabled = false; return m })(), [],
    /^(?=.*client ID could not be compared)(?=.*callback addresses not checked)(?=.*consent not checked)(?=.*assignments not checked)Incomplete check/],
]
for (const [label, app, manifest, addresses, caveat] of states) test("never an unconditional all-clear: " + label, () => {
  const result = checkManifest(JSON.stringify(manifest), app, addresses)
  const summary = summarize(result, app.key)
  assert.deepEqual(blocks(result), [], "nothing else is wrong in this state")
  assert.match(summary.headline, caveat)
  assert.doesNotMatch(summary.headline, /^Nothing in this manifest blocks (sign-in|access)( · \d+ recommendations?| · No recommendations)?$/)
  for (const group of summary.groups) {
    assert.doesNotMatch(group.intro, /works today/i)
    for (const item of group.rows.filter(row => row.unchecked)) assert.doesNotMatch(item.detail, /works today|sign-in works/i)
  }
})

test("only a complete result without consent or assignment findings says nothing in this manifest blocks sign-in", () => {
  for (const [app, manifest] of [[msp, good()], [portal, good(portal)], [partner, { appId: clientId }]]) {
    const result = checkManifest(JSON.stringify(manifest), app, [uri])
    assert.equal(result.incomplete, undefined)
    assert.ok(result.rows.every(row => !row.unchecked))
    assert.equal(summarize(result, app.key).headline, "Nothing in this manifest blocks " + (app === partner ? "access" : "sign-in") + " · No recommendations")
  }
  // A real blocker is never softened by a caveat: it leads, the caveat follows.
  const m = good()
  m.requiredResourceAccess.pop()
  m.api.oauth2PermissionScopes[0].isEnabled = false
  assert.equal(headline(checkManifest(JSON.stringify(m), noClientId(msp), [])), "1 setting blocks sign-in · client ID could not be compared · callback addresses not checked · No recommendations")
})

test("staff roles: assignable to people decides whether anybody can sign in", () => {
  const both = good()
  both.appRoles.forEach(role => role.allowedMemberTypes = ["Application"])
  const result = run(both)
  assert.deepEqual(blocks(result), ["Staff roles"])
  assert.match(row(result, "blocks", "Staff roles").detail, /nobody can sign in to the partner console/)
  const adminOnly = good()
  adminOnly.appRoles[0].allowedMemberTypes = ["Application"]
  assert.deepEqual(blocks(run(adminOnly)), ["Partner.Admin"])
  assert.match(row(run(adminOnly), "blocks", "Partner.Admin").detail, /No administrator can be assigned/)
  // Existing assignments of a disabled role keep working: advice, with assignments unchecked.
  const disabled = good()
  disabled.appRoles[0].isEnabled = false
  assert.deepEqual(blocks(run(disabled)), [])
  assert.equal(row(run(disabled), "recommended", "Partner.Admin").unchecked, "assignments not checked")
  const operatorOnly = good()
  operatorOnly.appRoles[0].allowedMemberTypes = ["Application"]
  operatorOnly.appRoles = [operatorOnly.appRoles[0], operatorOnly.appRoles[1]]
  assert.ok(!blocks(run(operatorOnly)).includes("Staff roles"))
})

test("Partner Center: entries of unknown APIs are not given an origin", () => {
  const m = { appId: clientId, requiredResourceAccess: [{ resourceAppId: "44444444-4444-4444-4444-444444444444", resourceAccess: [{ id: scope, type: "Scope" }] }] }
  const result = run(m, partner)
  assert.equal(row(result, "separate", "Legacy Azure AD Graph entries"), undefined)
  assert.doesNotMatch(row(result, "separate", "Entries for other APIs").detail, /App management|legacy|usually come/)
  assert.deepEqual(names(result, "recommended"), [])
})
