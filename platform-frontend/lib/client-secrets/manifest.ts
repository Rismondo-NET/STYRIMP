import type { ClientSecretStatus } from "../../types/client-secrets"

export const manifestLimit = 1024 * 1024
export const roles = [
  "Partner.Admin", "Partner.DeviceOperator", "Customer.Viewer", "Customer.DeviceOperator",
  "Customer.LicenseManager", "Customer.BillingReader", "Customer.Admin",
]
export const graphScopes = {
  openid: "37f7f235-527c-4136-accd-4a02d197296e",
  profile: "14dad69e-099b-42c9-810b-d002981feec1",
  email: "64a6cdd6-aab1-4aaf-94b8-3cc8405e90d0",
  offline_access: "7427e0e9-2fba-42fe-b0c0-848c9e6a8182", // Public Microsoft permission ID, gitleaks:allow
}
const graph = "00000003-0000-0000-c000-000000000000"
const billing = "7c3e1994-38ff-4412-a99b-9369f6bb7706"
const billingDelegated = "8804798e-5934-4e30-8ce3-ef88257cecd4"
const userRead = "e1fe6dd8-ba31-4d61-89e7-88639da4683d"
const auth = "Authentication > Web"
const permissions = "API permissions"
export const oversized = "The manifest exceeds 1 MiB. Choose a smaller JSON file."
const download = "Open Entra ID > App registrations > your app > Manifest and download the Microsoft Graph JSON."

type Row = { status: "Matches" | "Needs a change" | "Check separately" | "Hint"; name: string; detail: string }
export type Report = { error?: string; warning?: string; rows: Row[] }
type Fields = Record<string, unknown>
const object = (value: unknown): value is Fields => !!value && typeof value === "object" && !Array.isArray(value)
const array = (value: unknown): unknown[] => Array.isArray(value) ? value : []
const objects = (value: unknown) => array(value).filter(object)
const guid = (value: unknown) => typeof value === "string" && /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(value) ? value.toLowerCase() : ""

// Never include arbitrary strings from the file in results, even in error messages.
function hasSecret(root: Fields) {
  for (const credential of [...objects(root.passwordCredentials), ...objects(root.keyCredentials)]) {
    if (credential.value || credential.secretText || credential.key) return true
  }
  const pattern = /-----BEGIN [A-Z ]{0,30}PRIVATE KEY|eyJ[\w-]{4,256}\.|[\w.-]{3}~[\w.~_-]{16,}|(?:secret|password|token)=/i
  const stack: unknown[] = [root]
  while (stack.length) {
    const node = stack.pop()
    if (typeof node === "string") {
      if (pattern.test(node)) return true
    } else if (Array.isArray(node)) {
      for (const item of node) stack.push(item)
    } else if (object(node)) {
      for (const [key, value] of Object.entries(node)) {
        if (typeof value === "string" && value && /secret|password|token$|^key$|privatekey/i.test(key)) return true
        stack.push(value)
      }
    }
  }
  return false
}

function addressIssue(value: unknown, expected: string[]) {
  if (typeof value !== "string") return "Invalid address"
  if (value.includes("*")) return "Wildcard"
  if (/^http:/i.test(value)) return "HTTP instead of HTTPS"
  if (value.endsWith("/") && expected.includes(value.slice(0, -1))) return "Trailing slash"
  if (!URL.canParse(value) || !value.startsWith("https://")) return "Invalid HTTPS address"
  const origin = new URL(value).origin
  if (expected.some(uri => uri.startsWith(origin + "/"))) return "Different path or suffix"
  return "Different host or port"
}

export function checkManifest(text: string, app: Pick<ClientSecretStatus, "key" | "clientId">, redirects: string[]): Report {
  const rows: Row[] = []
  if (text.length > manifestLimit || new TextEncoder().encode(text).length > manifestLimit) return { rows, error: oversized }
  let m: unknown
  try { m = JSON.parse(text) } catch { return { rows, error: "Cannot read this JSON. " + download } }
  if (!object(m)) return { rows, error: download }
  const warning = hasSecret(m) ? "Possible secret detected. Credential values are ignored. Use a fresh download without secret values." : undefined
  if (["replyUrlsWithType", "oauth2Permissions", "accessTokenAcceptedVersion", "allowPublicClient", "oauth2AllowImplicitFlow"].some(key => key in m))
    return { rows, warning, error: "This is the older Azure AD Graph format. " + download }
  if (!("appId" in m || "signInAudience" in m || "api" in m || "web" in m)) return { rows, warning, error: download }

  function rule(name: string, matches: boolean, problem: string, where: string) {
    rows.push({ name, status: matches ? "Matches" : "Needs a change", detail: matches ? "" : problem + " · " + where })
  }
  function note(name: string, detail: string, status: "Hint" | "Check separately" = "Check separately") {
    rows.push({ name, detail, status })
  }
  const id = guid(m.appId)
  const customer = app.key === "CUSTOMER_PORTAL_CLIENT_SECRET"
  const partner = app.key === "PARTNER_CENTER_CLIENT_SECRET"
  const audience = ["AzureADMyOrg", "AzureADMultipleOrgs", "AzureADandPersonalMicrosoftAccount", "PersonalMicrosoftAccount"]
    .find(value => value === m.signInAudience) || "Missing or unknown"
  if (app.clientId || !id) rule("Application ID", !!id && id === app.clientId?.toLowerCase(),
    (id || "Missing or invalid") + ". Expected " + (app.clientId || "a client ID") + ". Check the selected app.", "Overview")
  else note("Application ID", "No client ID saved yet. Compare Overview with Settings > Customer sign-in.")
  const access = objects(m.requiredResourceAccess).flatMap(resource =>
    objects(resource.resourceAccess).map(item => ({ resource: guid(resource.resourceAppId), id: guid(item.id), type: item.type })))
  const requested = (resource: string, permission: string, type: string) => !!resource && !!permission &&
    access.some(item => item.resource === resource && item.id === permission && item.type === type)
  if (partner) {
    note("Account type", audience + ". Keep the account type created by Partner Center. Verify the App ID under App management.")
    if (access.some(item => item.id === billing || item.id === billingDelegated))
      rule("PartnerBilling.Read.All", requested(graph, billing, "Role"), "Wrong API or type. Choose Microsoft Graph > Application for Azure costs.", permissions)
    else note("Azure costs", "PartnerBilling.Read.All is absent. Add Microsoft Graph > Application in API permissions only for Azure costs.", "Hint")
    note("Partner Center access", "Check the web app and key in App management. No delegated permission or redirect is required.")
  } else {
    const expected = customer ? "AzureADMultipleOrgs" : "AzureADMyOrg"
    rule("Account type", audience === expected, audience + ". Expected " + expected + ".", "Manifest > signInAudience")
    const web = object(m.web) ? m.web : {}
    const addresses = array(web.redirectUris)
    if (!redirects.length) note("Web redirects", "Console address unavailable. Check Settings > General.")
    for (const uri of redirects) rule(uri, addresses.includes(uri), "Missing Web address. Add the exact address above.", auth)
    const extras = new Set(addresses.filter(uri => !redirects.includes(uri as string)).map(uri => addressIssue(uri, redirects)))
    for (const reason of extras) {
      if (reason === "Different host or port" || reason === "Different path or suffix" || reason === "Trailing slash" && redirects.every(uri => addresses.includes(uri)))
        note("Extra Web address", reason + ". Review other uses before removing it in Authentication > Web.", "Hint")
      else rule("Web redirect", false, reason + ". Use the exact HTTPS callback without a wildcard or final slash.", auth)
    }
    if ([m.spa, m.publicClient].some(platform => object(platform) && array(platform.redirectUris).length))
      if (customer) rule("Other platforms", false, "SPA or public client addresses are present. They work without the secret. Remove them. Every customer consents to this app.", "Authentication")
      else note("Other platforms", "SPA or public client addresses are present. STYRIMP uses Authentication > Web.", "Hint")
    const implicit = object(web.implicitGrantSettings) ? web.implicitGrantSettings : {}
    const off = (flag: unknown) => flag == null || flag === false
    rule("Implicit grant", off(implicit.enableAccessTokenIssuance) && off(implicit.enableIdTokenIssuance),
      "Enabled or invalid. Clear both implicit grant boxes.", "Authentication")
    rule("Public client flows", off(m.isFallbackPublicClient), "Enabled or invalid. Set Allow public client flows to No.", "Authentication")
    const api = object(m.api) ? m.api : {}
    const version = api.requestedAccessTokenVersion
    rule("Access token version", customer ? version === 2 : version == null || version === 1 || version === 2,
      (version == null ? "Default" : version === 1 ? "Version 1" : "Invalid version") + ". Expected " + (customer ? "2" : "null, 1 or 2") + ".", "Manifest > api.requestedAccessTokenVersion")
    const uri = "api://" + (app.clientId || id)
    rule("Application ID URI", !!(app.clientId || id) && array(m.identifierUris).includes(uri),
      "Missing or different. Use " + (app.clientId || id ? uri : "api:// followed by the client ID") + ".", "Expose an API")
    const scopes = objects(api.oauth2PermissionScopes).filter(scope => scope.value === "access_as_user")
    const scope = scopes[0]
    rule("access_as_user", scopes.length === 1 && !!guid(scope.id) && scope.isEnabled === true && scope.type === "Admin",
      (!scope ? "Missing" : scopes.length > 1 ? "Duplicate" : scope.isEnabled !== true ? "Disabled" : scope.type !== "Admin" ? "Wrong consent type" : "Invalid scope ID") +
      ". Use one enabled access_as_user scope with Admins only.", "Expose an API")
    const claims = objects(object(m.optionalClaims) && m.optionalClaims.accessToken).map(item => item.name)
    if (customer) {
      for (const claim of ["acct", "amr", "email", "idtyp"]) {
        if (claim === "email" && !claims.includes(claim)) note("email", "Optional address missing. Add email in Manifest > optionalClaims.accessToken for updates.", "Hint")
        else rule(claim === "idtyp" ? "No idtyp claim" : claim, claims.includes(claim) === (claim !== "idtyp"),
          claim === "idtyp" ? "Present. Remove idtyp from user tokens." : "Missing. Add " + claim + ".", "Manifest > optionalClaims.accessToken")
      }
    } else {
      rule("acct", claims.filter(name => name === "acct").length === 1,
        "Add acct exactly once to the access token for the staff check.", "Token configuration > Add optional claim > Access")
      const entries = objects(m.appRoles)
      for (const name of roles) {
        const matches = entries.filter(role => role.value === name)
        const members = array(matches[0]?.allowedMemberTypes)
        rule(name, matches.length === 1 && matches[0].isEnabled === true && members.length === 1 && members[0] === "User",
          (!matches.length ? "Missing or different spelling" : matches.length > 1 ? "Duplicate" : matches[0].isEnabled !== true ? "Disabled" : "Wrong member types") +
          ". Enable this exact value for Users/Groups only.", "App roles")
      }
      if (entries.some(role => typeof role.value === "string" && !roles.includes(role.value) && roles.some(name => name.toLowerCase() === String(role.value).toLowerCase())))
        note("App role spelling", "Another role differs from a STYRIMP role only in upper and lower case. STYRIMP refuses people assigned to it.", "Hint")
    }
    for (const [name, permission] of Object.entries(graphScopes))
      rule("Microsoft Graph · " + name, requested(graph, permission, "Scope"), "Missing or wrong type. Add " + name + " as Delegated.", permissions)
    rule("My APIs · access_as_user", requested(id, guid(scope?.id), "Scope"),
      "Missing or different scope ID, API or type. Choose this app’s delegated access_as_user.", permissions)
    if (access.some(item => item.resource === graph && item.id === userRead))
      note("User.Read", "STYRIMP does not use this permission. Check with other owners before removing it in API permissions.", "Hint")
    note("Assignments", customer ? "Check approvals on the customer page." : "Check Partner.Admin under Enterprise apps > Users and groups.")
  }
  // Consent grants everything the app lists, for the customer app in every customer directory.
  const expected = (item: typeof access[number]) => item.resource === graph && (item.type === "Scope"
      ? Object.values(graphScopes).includes(item.id) || item.id === userRead : partner && item.id === billing)
    || !partner && !!id && item.resource === id && item.type === "Scope"
  const extra = access.filter(item => !expected(item) && !(partner && item.id === billingDelegated))
  const applications = extra.filter(item => item.type !== "Scope").length
  const total = extra.length + " not used by STYRIMP" + (applications ? ", " + applications + " of them not delegated" : "")
  if (extra.length && (customer || !partner && applications))
    rule("Extra permissions", false, total + ". Remove them. Consent would grant them too" + (customer ? " in every customer directory." : "."), permissions)
  else if (extra.length) note("Extra permissions", total + ". Ask the owners of other integrations before removing them in API permissions.", "Hint")
  note("Consent and expiry", "Verify grants in API permissions" + (customer ? " and each customer directory" : "") + ". Verify expiry in Certificates & secrets.")
  return { rows, warning }
}
