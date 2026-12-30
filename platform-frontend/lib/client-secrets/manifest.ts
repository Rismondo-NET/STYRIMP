import template from "./manifest-template.json" with { type: "json" }
import { hostError } from "../general-settings.ts"
import { CLIENT_SECRET_LABELS, type ClientSecretKey, type ClientSecretStatus } from "../../types/client-secrets.ts"

export const manifestLimit = 1024 * 1024
export const roles = template.staff.appRoles.map(role => role.value)
export const graphScopes = Object.fromEntries(template.graphScopes.map(({ name, id }) => [name, id]))
const { graph } = template
const billing = "7c3e1994-38ff-4412-a99b-9369f6bb7706"
const azureAdGraph = "00000002-0000-0000-c000-000000000000" // Windows Azure Active Directory, Microsoft Learn: Azure AD Graph permissions
const billingDelegated = "8804798e-5934-4e30-8ce3-ef88257cecd4"
const userRead = "e1fe6dd8-ba31-4d61-89e7-88639da4683d"
const userInvite = "63dd7cd9-b489-4adf-a28c-ac38b9a0f962" // Delegated User.Invite.All, Microsoft Graph permissions reference
const auth = "Authentication > Web"
const permissions = "API permissions"
export const oversized = "The manifest exceeds 1 MiB. Choose a smaller JSON file."
const download = "Open Entra ID > App registrations > your app > Manifest and download the Microsoft Graph JSON."
const others = " Check other uses of this app before you change it."

/**
 * Where a finding belongs. "blocks" and "staff" (the acct claim of the MSP app) are what makes sign-in fail.
 * "review" is the customer app listing permissions every customer would grant. "recommended" is advice.
 * "separate" is what a manifest cannot show.
 */
export type Level = "blocks" | "staff" | "review" | "recommended" | "matches" | "separate"
/** `unchecked` names what a finding depends on and the manifest cannot show. The headline then never promises success. */
export type Row = { level: Level; name: string; detail: string; unchecked?: string }
/** `incomplete` lists what could not be compared. The result is then never an all-clear. */
export type Report = { error?: string; warning?: string; incomplete?: string[]; rows: Row[] }
type Fields = Record<string, unknown>
const object = (value: unknown): value is Fields => !!value && typeof value === "object" && !Array.isArray(value)
const array = (value: unknown): unknown[] => Array.isArray(value) ? value : []
const objects = (value: unknown) => array(value).filter(object)
const guid = (value: unknown) => typeof value === "string" && /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(value) ? value.toLowerCase() : ""

// UUIDv5, with the new application's client ID as namespace, as in Python uuid.uuid5.
// These are public identifiers. Reopening setup must never change a published scope or role ID.
async function definitionId(clientId: string, value: string) {
  const namespace = clientId.replaceAll("-", "").match(/../g)!.map(pair => parseInt(pair, 16))
  const bytes = new Uint8Array([...namespace, ...new TextEncoder().encode(value)])
  const id = new Uint8Array(await crypto.subtle.digest("SHA-1", bytes), 0, 16)
  id[6] = (id[6] & 15) | 80
  id[8] = (id[8] & 63) | 128
  const hex = Array.from(id, byte => byte.toString(16).padStart(2, "0")).join("")
  return [hex.slice(0, 8), hex.slice(8, 12), hex.slice(12, 16), hex.slice(16, 20), hex.slice(20)].join("-")
}

/** An app whose IDs cannot be read could be the one entered. Then no manifest is safe to offer. */
export function manifestBlocked(id: string, app: ClientSecretKey, apps: readonly ClientSecretStatus[]) {
  if (apps.some(({ clientId, configured, unreadable, replacement }) =>
    unreadable || configured && !clientId || replacement?.state === "unreadable" || replacement?.originalUnreadable))
    return "The saved apps cannot be read, so STYRIMP cannot check whether this app is in use. Resolve the warning in Settings > App registrations first."
  const entered = id.trim().toLowerCase()
  const owner = entered && apps.find(({ clientId, replacement }) =>
    [clientId, replacement?.previousId, replacement?.preparedId].some(saved => saved?.toLowerCase() === entered))
  if (!owner) return null
  return `${CLIENT_SECRET_LABELS[owner.key]} already uses this app. ` + (owner.key === app
    ? "Choose Check manifest in Settings > App registrations." : "Register a separate app and enter its client ID.")
}

function validCallback(uri: string, customer: boolean) {
  if (!URL.canParse(uri)) return false
  const url = new URL(uri)
  const path = customer ? "/api/customer-auth/callback/customer" : "/api/auth/callback/azure-ad"
  return url.protocol === "https:" && url.port !== "0" && !hostError(url.hostname, null) && uri.endsWith(path) && uri.slice(0, -path.length).toLowerCase() === url.origin
}

// Two saves: the scope must exist before the app can request it. Each block holds everything STYRIMP needs.
// deploy/questions.py builds the same text from the same template.
export async function buildManifest(key: ClientSecretKey, clientId: string, redirects: string[]) {
  const appId = guid(clientId.trim())
  if (!appId || /^0{8}-(0{4}-){3}0{12}$/.test(appId))
    throw new Error("Copy the Application (client) ID from Overview as a complete GUID with hyphens.")
  const format = (settings: Fields) => JSON.stringify({ appId, ...settings }, null, 2)
  if (key === "PARTNER_CENTER_CLIENT_SECRET") throw new Error("Create this app in Partner Center.")
  const customer = key === "CUSTOMER_PORTAL_CLIENT_SECRET"
  if (!redirects.length || redirects.some(uri => !validCallback(uri, customer)) || new Set(redirects.map(uri => new URL(uri).hostname)).size !== redirects.length)
    throw new Error("Check the HTTPS callback addresses in Settings > General. Each needs a different valid host.")
  if (redirects.some(uri => uri.length > 256))
    throw new Error("Microsoft limits a redirect address to 256 characters. Use a shorter host name.")
  const { signInAudience, scope, optionalClaims } = customer ? template.customer : template.staff
  const id = await definitionId(appId, template.scope.value)
  const settings = {
    signInAudience,
    identifierUris: ["api://" + appId],
    api: {
      ...(customer && { requestedAccessTokenVersion: template.customer.requestedAccessTokenVersion }),
      oauth2PermissionScopes: [{ id, ...template.scope, ...scope }],
    },
    optionalClaims,
    ...(!customer && { appRoles: await Promise.all(template.staff.appRoles.map(async role =>
      ({ id: await definitionId(appId, role.value), ...role }))) }),
    web: { redirectUris: redirects },
  }
  return [format(settings), format({ ...settings, requiredResourceAccess: [
    { resourceAppId: graph, resourceAccess: template.graphScopes.map(({ id, type }) => ({ id, type })) },
    { resourceAppId: appId, resourceAccess: [{ id, type: "Scope" }] },
  ] })]
}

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

const extraAddress: Record<string, string> = {
  "Wildcard": "A wildcard accepts more sign-in responses than STYRIMP needs.",
  "HTTP instead of HTTPS": "An http address is not encrypted.",
  "Trailing slash": "STYRIMP uses the address without the final slash.",
  "Invalid address": "An entry is not an address.",
}

// Entra matches a callback address exactly. This finds an entry that looks like it, only to say that it does not count.
function resembles(address: unknown, uri: string) {
  const plain = (value: string) => value.replace(/^https?:\/\//i, "").toLowerCase()
  return typeof address === "string" && address !== uri && plain(address).startsWith(plain(uri).split("/")[0].replace(/:\d+$/, ""))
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

  const incomplete: string[] = []
  const add = (level: Level, name: string, detail: string, unchecked?: string) => { rows.push({ level, name, detail, ...(unchecked && { unchecked }) }) }
  /** A setting that matches is listed as such, otherwise it lands in the given group. */
  function rule(level: Level, name: string, matches: boolean, problem: string) {
    if (matches) add("matches", name, "")
    else add(level, name, problem)
  }
  const claimEntries = (token: string) => objects(object(m.optionalClaims) && m.optionalClaims[token])
  const hasProperty = (item: Fields, property: string) => array(item.additionalProperties).includes(property)
  const id = guid(m.appId)
  const customer = app.key === "CUSTOMER_PORTAL_CLIENT_SECRET"
  const partner = app.key === "PARTNER_CENTER_CLIENT_SECRET"
  const audience = ["AzureADMyOrg", "AzureADMultipleOrgs", "AzureADandPersonalMicrosoftAccount", "PersonalMicrosoftAccount"]
    .find(value => value === m.signInAudience) || "Missing or unknown"
  if (app.clientId) rule("blocks", "Application ID", !!id && id === app.clientId.toLowerCase(),
    "The Application (client) ID in this file is not the one saved in STYRIMP (" + app.clientId +
    "). You may have downloaded another app’s manifest. Compare Overview.")
  else {
    incomplete.push("client ID could not be compared")
    add("separate", "Application ID", "No client ID is saved, so the file could not be compared with the app in STYRIMP. " +
      (customer ? "Customer sign-in stays off until the app is saved in Settings > Customer sign-in. Compare Overview there." : "Compare Overview with the card in Settings > App registrations."))
  }
  const access = objects(m.requiredResourceAccess).flatMap(resource =>
    objects(resource.resourceAccess).map(item => ({ resource: guid(resource.resourceAppId), id: guid(item.id), type: item.type })))
  const requested = (resource: string, permission: string, type: string) => !!resource && !!permission &&
    access.some(item => item.resource === resource && item.id === permission && item.type === type)
  const web = object(m.web) ? m.web : {}
  const addresses = array(web.redirectUris)
  const platforms = [m.spa, m.publicClient].flatMap(platform => object(platform) ? array(platform.redirectUris) : [])
  const implicit = object(web.implicitGrantSettings) ? web.implicitGrantSettings : {}
  const off = (flag: unknown) => flag == null || flag === false
  const api = object(m.api) ? m.api : {}
  const hasBillingRole = partner && requested(graph, billing, "Role")
  if (partner) {
    const unusedSetting = (name: string) => add("recommended", name,
      "STYRIMP uses client credentials only and does not use this setting. App management may have added it. Review it with the app’s owner before making changes.")
    if (addresses.length) unusedSetting("Web redirects")
    if (platforms.length) unusedSetting("SPA and mobile addresses")
    if (implicit.enableAccessTokenIssuance === true || implicit.enableIdTokenIssuance === true) unusedSetting("Implicit grant")
    if (m.isFallbackPublicClient === true) unusedSetting("Public client flows")
    if (array(m.identifierUris).length || objects(api.oauth2PermissionScopes).length) unusedSetting("Exposed API")
    add("separate", "Account type", audience + ". Keep the account type created by Partner Center. Verify the App ID under App management.")
    if (access.some(item => item.id === billing || item.id === billingDelegated))
      rule("recommended", "PartnerBilling.Read.All", hasBillingRole,
        "Only Azure usage and the Microsoft invoice import are affected: they cannot be read with this entry. Partner Center licenses and devices keep working. Choose Microsoft Graph > Application permissions in " + permissions + "." + others)
    else add("separate", "Azure usage and invoices", "PartnerBilling.Read.All is absent. Add Microsoft Graph > Application in API permissions only for Azure usage or the Microsoft invoice import.")
    add("separate", "Partner Center access", "Check the web app and key in App management. No delegated permission or redirect is required.")
  } else {
    // customer: the code signs in at the /organizations endpoint and refuses personal accounts itself.
    // MSP: the code signs in at the partner directory's own endpoint and checks the directory of every sign-in.
    const ok = customer ? audience === "AzureADMultipleOrgs" : audience === "AzureADMyOrg"
    // Microsoft: apps that support both personal accounts and Entra ID cannot use optional claims, and STYRIMP needs acct.
    const works = !customer && audience === "AzureADMultipleOrgs"
    const personalToo = audience === "AzureADandPersonalMicrosoftAccount"
    if (ok) add("matches", "Account type", "")
    else if (works) add("recommended", "Account type",
      "This app also accepts accounts of other directories. STYRIMP signs in at your partner directory and checks the directory of every sign-in, so this is no fault. Choose single tenant." + others)
    else if (personalToo) add("blocks", "Account type",
      "This app accepts personal Microsoft accounts together with work or school accounts. Microsoft does not support optional claims for such apps, and STYRIMP needs the acct claim. " +
      (customer ? "Choose work or school accounts in any organizational directory (multitenant)." : "Choose single tenant.") + " In Manifest, signInAudience.")
    else add("blocks", "Account type", audience + ". " + (customer
      ? "Customers sign in from their own directories. Choose work or school accounts in any organizational directory (multitenant)."
      : "Staff sign in at the partner directory. Choose single tenant.") + " In Manifest, signInAudience.")
    // Without the expected addresses nothing can be called missing or additional.
    if (!redirects.length) incomplete.push("callback addresses not checked")
    if (!redirects.length) add("separate", "Web redirects", "Console address unavailable. The callback and additional addresses were not checked. Check Settings > General, then check the manifest again.")
    for (const uri of redirects) {
      if (addresses.includes(uri)) { add("matches", uri, ""); continue }
      add("blocks", uri, "Required callback address is missing. Add exactly this address in " + auth + "." +
        (addresses.some(address => resembles(address, uri)) ? " A similar address is listed, but Entra compares exactly, so it does not count." : "") +
        (platforms.includes(uri) ? " It is listed under another platform, which does not work for this sign-in." : ""))
    }
    for (const reason of new Set(!redirects.length ? [] : addresses.filter(uri => !redirects.includes(uri as string)).map(uri => addressIssue(uri, redirects))))
      add("recommended", "Additional address", reason + ". " + (extraAddress[reason] ?? "STYRIMP does not use it.") +
        " It does not replace a required callback. Remove it in " + auth + " if nothing else uses it." + others)
    if (platforms.length) add("recommended", "SPA and mobile addresses",
      "Addresses under Single-page application or Mobile and desktop are present. STYRIMP signs in under Web with its secret. " +
      "STYRIMP does not need them." + others)
    rule("recommended", "Implicit grant", off(implicit.enableAccessTokenIssuance) && off(implicit.enableIdTokenIssuance),
      "Access or ID tokens are issued straight from the sign-in page. STYRIMP uses the code flow and does not need it. Clear both boxes in Authentication." + others)
    rule("recommended", "Public client flows", off(m.isFallbackPublicClient),
      "Allow public client flows is Yes. It permits flows without a secret, such as device code. STYRIMP does not need it. Set it to No in Authentication." + others)
    const version = api.requestedAccessTokenVersion
    const versionText = version == null ? "Default (version 1)" : version === 1 ? "Version 1" : version === 2 ? "Version 2" : "An invalid version"
    rule("blocks", "Access token version", customer ? version === 2 : version == null || version === 1 || version === 2,
      versionText + ". " + (customer ? "STYRIMP refuses customer tokens that are not version 2.0. In Manifest, set api.requestedAccessTokenVersion to 2."
        : "Leave it at null, 1 or 2. In Manifest, check api.requestedAccessTokenVersion."))
    const uri = "api://" + (app.clientId || id)
    rule("blocks", "Application ID URI", !!(app.clientId || id) && array(m.identifierUris).includes(uri),
      "Missing. STYRIMP asks Entra for " + (app.clientId || id ? uri + "/access_as_user" : "api:// followed by the client ID and /access_as_user") +
      ". In Expose an API, set the Application ID URI to " + (app.clientId || id ? uri : "api:// followed by the client ID") + ".")
    const scopes = objects(api.oauth2PermissionScopes).filter(scope => scope.value === "access_as_user")
    const scope = scopes[0]
    const scopeUsable = scopes.length === 1 && !!guid(scope.id) && scope.isEnabled === true
    rule("blocks", "access_as_user", scopeUsable,
      (!scope ? "Missing" : scopes.length > 1 ? "Duplicate" : scope.isEnabled !== true ? "Disabled" : "Invalid scope ID") +
      ". STYRIMP asks for this scope at every sign-in. In Expose an API, keep one enabled scope named access_as_user.")
    if (scopeUsable) rule("recommended", "Who can consent to access_as_user", scope?.type === "Admin",
      "Admins and users. Sign-in does not need it to be Admins only, but Admins only keeps the consent with administrators, as the guide says." + others)
    const accessClaims = claimEntries("accessToken")
    const claims = accessClaims.map(item => item.name)
    const acct = claims.filter(name => name === "acct").length
    if (customer) {
      const place = " In Manifest, optionalClaims.accessToken."
      rule("blocks", "acct", acct === 1, acct ? "Listed twice. If Entra issues two values, STYRIMP refuses the sign-in. Remove the duplicate." + place : "Missing. Customer sign-in needs acct too: without it STYRIMP cannot tell a member of the customer’s directory from an outside account and refuses the sign-in. Add acct." + place)
      rule("blocks", "amr", claims.includes("amr"), "Missing. Without it STYRIMP cannot see multifactor authentication and refuses the sign-in. Add amr." + place)
      // Microsoft: idtyp reaches user tokens only with include_user_token. Without it, it marks app-only tokens.
      rule("blocks", "No idtyp in user tokens", !accessClaims.some(item => item.name === "idtyp" && hasProperty(item, "include_user_token")),
        "idtyp is set to appear in user tokens (include_user_token). STYRIMP refuses tokens that carry idtyp. Remove idtyp or its include_user_token property." + place)
      rule("recommended", "email", claims.includes("email"), "Missing. STYRIMP uses it only as the address for updates. Add email." + place)
    } else {
      if (acct === 1) add("matches", "acct", "")
      else if (!acct) add("staff", "acct claim missing", "Not in the access token. Staff sign-in is refused without it. Open Token configuration > Add optional claim, " +
        "select Access, choose acct and select Add. Then sign out of STYRIMP and sign in again.")
      else add("staff", "acct claim listed twice", "STYRIMP needs exactly one acct value. If Entra issues two, staff sign-in is refused. " +
        "Remove the duplicate in Manifest > optionalClaims.accessToken, then sign out of STYRIMP and sign in again.")
      // Microsoft: emit_as_roles drops the assigned app roles from the roles claim.
      const grouped = typeof m.groupMembershipClaims === "string" && m.groupMembershipClaims !== "None"
      if (grouped && accessClaims.some(item => item.name === "groups" && hasProperty(item, "emit_as_roles")))
        add("blocks", "Groups as roles", "The access token is set to emit groups as roles (emit_as_roles). Then the assigned app roles are not in the roles claim and STYRIMP refuses staff. " +
          "Remove emit_as_roles from the groups claim in Manifest > optionalClaims.accessToken.")
      const entries = objects(m.appRoles)
      const find = (name: string) => entries.filter(role => role.value === name)
      const usable = (name: string) => {
        const found = find(name)
        return found.length === 1 && found[0].isEnabled === true && array(found[0].allowedMemberTypes).includes("User")
      }
      const problem = (name: string) => {
        const found = find(name)
        return !found.length ? "Missing or different spelling" : found.length > 1 ? "Duplicate" : found[0].isEnabled !== true ? "Disabled" : "Not for Users/Groups"
      }
      const forUsers = (name: string) => find(name).length === 1 && array(find(name)[0].allowedMemberTypes).includes("User")
      const admin = find("Partner.Admin")
      if (!forUsers("Partner.Admin") && !forUsers("Partner.DeviceOperator"))
        add("blocks", "Staff roles", "Neither Partner.Admin nor Partner.DeviceOperator can be assigned to people: each is missing, duplicated or allowed only for applications. " +
          "STYRIMP refuses anyone without one of them, so nobody can sign in to the partner console. In App roles, create them for Users/Groups. Values are case-sensitive.")
      else {
        if (usable("Partner.Admin")) add("matches", "Partner.Admin", "")
        else if (admin.length === 1 && !forUsers("Partner.Admin")) add("blocks", "Partner.Admin", "Allowed only for applications. No administrator can be assigned. In App roles, set Allowed member types to Users/Groups.")
        else if (admin.length === 1) add("recommended", "Partner.Admin", "Disabled. Microsoft keeps a disabled role in the tokens of people already assigned, so they can still sign in, but nobody new can be assigned. " +
          "In App roles, enable it so administrators can be assigned." + others, "assignments not checked")
        else add("blocks", "Partner.Admin", problem("Partner.Admin") + ". Without this exact role nobody can sign in as administrator. In App roles, create it for Users/Groups. Values are case-sensitive.")
        rule("recommended", "Partner.DeviceOperator", usable("Partner.DeviceOperator"),
          problem("Partner.DeviceOperator") + ". Only people with this role use it, so administrators are not affected. In App roles, create it for Users/Groups to assign it.")
      }
      if (roles.some(name => array(find(name)[0]?.allowedMemberTypes).some(type => type !== "User")))
        add("recommended", "App role member types", "A STYRIMP role is also allowed for applications. Only users and groups need it. Set Allowed member types to Users/Groups." + others)
      if (entries.some(role => typeof role.value === "string" && role.value.startsWith("Customer.")))
        add("recommended", "Customer app roles", "Roles named Customer.* are no longer used by STYRIMP. Customers get their role in STYRIMP." + others)
      if (entries.some(role => typeof role.value === "string" && !roles.includes(role.value) && roles.some(name => name.toLowerCase() === String(role.value).toLowerCase())))
        add("recommended", "App role spelling", "Another role differs from a STYRIMP role only in upper and lower case. STYRIMP refuses people assigned to it.")
    }
    // Microsoft documents these four as scopes that need no admin consent. STYRIMP requests them in the sign-in request itself.
    const missingScopes = Object.entries(graphScopes).filter(([, permission]) => !requested(graph, permission, "Scope")).map(([name]) => name)
    if (missingScopes.length) add("recommended", "OpenID Connect permissions",
      "Not listed as Delegated: " + missingScopes.join(", ") + ". STYRIMP requests all four when people sign in and when it renews the session, so a missing entry alone is no fault. " +
      "The code needs openid, profile and offline_access. email is optional. Listing them only makes admin consent predictable: an administrator grants it once where people may not consent themselves. Add them in " + permissions + " > Microsoft Graph > Delegated.")
    else add("matches", "OpenID Connect permissions", "")
    // Grant admin consent covers only listed permissions. An existing grant keeps working when the entry is removed later.
    if (scopeUsable) {
      if (requested(id, guid(scope?.id), "Scope")) add("matches", "My APIs · access_as_user", "")
      else add("recommended", "My APIs · access_as_user",
        "Not listed as Delegated, or listed with a different scope ID. An existing consent keeps working, but Grant admin consent cannot grant a permission that is not listed, " +
        "so list this app’s delegated access_as_user under " + permissions + " > Add a permission > My APIs. Review the request and verify consent in each sign-in directory.", "consent not checked")
    }
    if (access.some(item => item.resource === graph && item.id === userRead))
      add("recommended", "User.Read", "STYRIMP does not use this permission: profile data comes from the sign-in claims. Review it with the app’s owner instead of removing it at once. " +
        "Removing the entry does not revoke consent already granted: check Enterprise apps > Permissions.")
    add("separate", "Assignments", customer ? "Check approvals on the customer page." : "Check Partner.Admin for your account and a role for each staff member under Enterprise apps > Users and groups.")
  }
  // Consent grants everything the app lists, for the customer app in every customer directory.
  const own = access.find(item => item.resource === id && item.type === "Scope" && item.id === guid(objects(api.oauth2PermissionScopes).find(scope => scope.value === "access_as_user")?.id))
  const expected = (item: typeof access[number]) => partner
    ? item.resource === graph && item.type === "Role" && item.id === billing
    : item === own || item.resource === graph && item.type === "Scope" && (Object.values(graphScopes).includes(item.id) || item.id === userRead)
  // Without the billing role, the dedicated billing finding already explains a wrong entry.
  const unused = access.filter(item => !expected(item) && !(partner && !hasBillingRole && (item.id === billing || item.id === billingDelegated)))
  // The Partner Center app gets entries for other APIs from App management. They are not a finding.
  const managed = partner ? unused.filter(item => item.resource !== graph) : []
  const extra = unused.filter(item => !managed.includes(item))
  // Only the resource whose ID Microsoft documents is described as legacy. For every other API the origin is not known.
  const legacy = managed.filter(item => item.resource === azureAdGraph)
  if (legacy.length) add("separate", "Legacy Azure AD Graph entries", "Entries for the legacy Azure AD Graph (Windows Azure Active Directory) usually come with the web app from App management. " +
    "STYRIMP signs in with its key and uses none of them. Leave them to the app’s owner and do not replace them with Microsoft Graph permissions.")
  if (managed.length > legacy.length) add("separate", "Entries for other APIs", "Entries for other APIs are listed and their origin is not known. STYRIMP signs in with its key and uses none of them. " +
    "Ask the app’s owner what they are for before you change anything. Do not replace them with Microsoft Graph permissions.")
  const applications = extra.filter(item => item.type !== "Scope").length
  const total = extra.length + " not used by STYRIMP" + (applications ? ", " + applications + " of them not delegated" : "")
  const invite = extra.some(item => item.resource === graph && item.id === userInvite) ? " They include User.Invite.All." : ""
  const delegatedBilling = partner && extra.some(item => item.id === billingDelegated) ? " Delegated PartnerBilling.Read.All is unused even when the application permission is present." : ""
  const otherApis = !customer && !partner && extra.some(item => item.resource !== graph) ? " Entries for other APIs, such as the Partner Center user_impersonation permissions, are not used by sign-in either." : ""
  if (extra.length) add(customer ? "review" : "recommended", "Extra permissions", customer
    ? total + "." + invite + " Every customer administrator who consents grants everything this app lists, in the customer’s own directory. Review these entries with the app’s owner before sharing the consent link. " +
      "Removing an entry does not revoke a grant already given: in each customer directory, check Enterprise apps > Permissions."
    : total + "." + invite + delegatedBilling + otherApis + " " + (!partner && applications ? "Consent in the partner directory would grant them too. " : "") +
      "Review them with the app’s owner instead of removing them at once. Removing an entry does not revoke consent already granted: check Enterprise apps > Permissions.")
  add("separate", "Consent and expiry", "Check admin and user grants in Enterprise apps > Permissions" + (customer ? ", including each customer directory" : "") + ". Verify expiry in Certificates & secrets.")
  return { rows, warning, ...(incomplete.length && { incomplete }) }
}

const groupTitles = (partner: boolean): Record<"blocks" | "staff" | "review" | "recommended", { title: string; intro: string }> => ({
  blocks: { title: partner ? "Blocks access" : "Blocks sign-in", intro: partner ? "Access fails while these are set this way." : "Sign-in fails while these are set this way. Fix them first." },
  staff: { title: "Staff check", intro: "STYRIMP proves that staff are members of your partner directory, not guests, with the acct claim. In this version staff sign-in is refused without it, with the message that staff membership could not be verified." },
  review: { title: "Review before customers consent", intro: "These do not stop sign-in. They matter because the customer app is consented to in every customer directory." },
  recommended: { title: "Recommended", intro: "None of these is a fault of the manifest by itself. Changing them is tidier or safer. Check other uses of the app before you remove something." },
})

/** What the person sees: one headline by result and the findings in groups. */
export function summarize(report: Report, key: string) {
  const partner = key === "PARTNER_CENTER_CLIENT_SECRET"
  const of = (level: Level) => report.rows.filter(row => row.level === level)
  const [blocks, staff, review, recommended] = [of("blocks"), of("staff"), of("review"), of("recommended")]
  const noun = partner ? "access" : "sign-in"
  const staffText = staff.map(row => row.name).join(", ")
  const incomplete = report.incomplete ?? []
  // One rule: only a complete result without consent-dependent findings may say nothing is wrong. Otherwise it says what was not checked.
  const caveats = [...incomplete, ...new Set(report.rows.map(row => row.unchecked).filter((text): text is string => !!text))]
  const lead = blocks.length ? blocks.length + (blocks.length === 1 ? " setting blocks " : " settings block ") + noun
    : staff.length ? "Staff check: " + staffText : incomplete.length ? "Incomplete check" : "Nothing in this manifest blocks " + noun
  const count = (list: Row[], one: string, many: string) => list.length + (list.length === 1 ? one : many)
  const headline = [lead, blocks.length && staff.length ? staffText : "", ...caveats,
    review.length ? count(review, " item to review first", " items to review first") : "",
    recommended.length ? count(recommended, " recommendation", " recommendations") : "No recommendations"].filter(Boolean).join(" · ")
  const titles = groupTitles(partner)
  const groups = ([["blocks", blocks], ["staff", staff], ["review", review], ["recommended", recommended]] as const)
    .filter(([, list]) => list.length)
    .map(([level, list]) => ({ level, ...titles[level], rows: list }))
  return { headline, groups, matches: of("matches"), separate: of("separate") }
}
