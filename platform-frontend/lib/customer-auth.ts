import { authDestination, isStaffRefusal } from "./sign-in-return.ts"
import { readCustomerApp } from "./client-secrets/store.mjs"
import { createHmac, createPublicKey, verify } from "node:crypto"
import { customFetch } from "@auth/core"
import type { NextAuthConfig } from "next-auth"
import { forgetRefresh, identity, refreshCustomer } from "./customer-refresh.ts"
import { getPlatformApiUrl } from "./api.ts"

const microsoft = "https://login.microsoftonline.com"
const authority = microsoft + "/organizations"
const endpoint = authority + "/oauth2/v2.0/token"
const keys = microsoft + "/common/discovery/v2.0/keys"
const personal = "9188040d-6c67-4c5b-b112-36a304b66dad"
const guid = (value: unknown): value is string => typeof value === "string" &&
  /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value) && !/^0[-0]+$/.test(value)

const runtime = globalThis as typeof globalThis & { customerConfigWarned?: boolean }

export async function customerApp() {
  try {
    const pair = await readCustomerApp()
    const clientId = pair.clientId?.trim().toLowerCase()
    const clientSecret = pair.clientSecret
    // Installation values that cannot be used are a fault to report, not an app that was never set up.
    const installed = process.env.CUSTOMER_PORTAL_CLIENT_ID?.trim() || process.env.CUSTOMER_PORTAL_CLIENT_SECRET?.trim()
    if (!clientId && !clientSecret && !installed) return null
    if (guid(clientId) && clientSecret) return { ...pair, clientId, clientSecret }
  } catch { /* Never fall back to installation values after a storage error. */ }
  if (!runtime.customerConfigWarned) console.warn("Customer sign-in disabled. Check STYRIMP - Customer Portal in Settings and its encrypted storage.")
  runtime.customerConfigWarned = true
  return null
}

export function customerCookies(secure: boolean, prefix = "customer") {
  const cookie = (key: string) => ({
    name: (secure ? "__Host-" : "") + prefix + "." + key,
    options: { httpOnly: true, secure, sameSite: "lax" as const, path: "/" },
  })
  return {
    sessionToken: cookie(prefix === "customer" ? "session" : "session-token"), callbackUrl: cookie("callback"), csrfToken: cookie("csrf"),
    state: cookie("state"), nonce: cookie("nonce"), pkceCodeVerifier: cookie("pkce"),
  }
}

const staff = /^(?:__Secure-|__Host-)?authjs\.session-token(?:\.\d+)?$/
const expired = (name: string) => name + "=; Max-Age=0; Path=/; HttpOnly; SameSite=Lax" + (name.startsWith("__") ? "; Secure" : "")

/** After a refused staff sign-in nobody stays signed in as staff, also not the person before on a shared browser. */
export function endRefusedStaffSession(request: Request, response: Response) {
  if (isStaffRefusal(response.headers.get("location")))
    for (const pair of request.headers.get("cookie")?.split(";") ?? []) {
      const name = pair.trim().split("=", 1)[0]
      if (staff.test(name)) response.headers.append("Set-Cookie", expired(name))
    }
  return response
}

export function clearOtherSession(request: Request, response: Response, customer: boolean) {
  const portal = /^(?:__Host-)?customer\.session(?:\.\d+)?$/
  const completed = response.headers.getSetCookie().find(line => {
    const [name, value] = line.split(";", 1)[0].split("=")
    return value && (customer ? portal : staff).test(name)
  })
  if (completed) {
    for (const pair of request.headers.get("cookie")?.split(";") ?? []) {
      const name = pair.trim().split("=", 1)[0]
      // After a mode change, discard the previous staff cookie too. It must
      // not become active again if the administrator switches back later.
      const previous = !customer && staff.test(name) && name.startsWith("__Host-") !== completed.startsWith("__Host-")
      if (previous || (customer ? staff : portal).test(name))
        response.headers.append("Set-Cookie", expired(name))
    }
  }
  return response
}

function payload(token: string) {
  return JSON.parse(Buffer.from(token.split(".")[1], "base64url").toString())
}

export function needsConsent(error: unknown, description: unknown) {
  return error === "consent_required" || (typeof error === "string" && typeof description === "string" &&
    /AADSTS(?:65001|90094|900941)\b/.test(description))
}

// Auth.js only resolves Microsoft's issuer template for the built-in provider IDs.
// Supply pinned discovery metadata per callback. Resolve its issuer after the code
// exchange, before Auth.js checks issuer, audience, lifetime and nonce. Never use
// token data to select a network destination.
function customerFetch(send: typeof fetch, consent: () => void, personalAccount: () => void) {
  const metadata = { issuer: authority + "/v2.0", token_endpoint: endpoint, userinfo_endpoint: "https://graph.microsoft.com/oidc/userinfo" }
  return async (url: RequestInfo | URL, init?: RequestInit) => {
    if (url.toString() === authority + "/v2.0/.well-known/openid-configuration") {
      const discovery = Response.json(metadata)
      discovery.json = async () => metadata
      return discovery
    }
    if (url.toString() !== endpoint) throw new Error("Unexpected authentication endpoint.")
    const result = await send(endpoint, { ...init, redirect: "error", signal: AbortSignal.timeout(15000) })
    if (!result.ok) {
      const problem = await result.clone().json().catch(() => null)
      if (needsConsent(problem?.error, problem?.error_description)) consent()
      return result
    }
    const { id_token: id, access_token: access } = await result.clone().json()
    const { tid, oid, iss } = payload(id)
    if (String(tid).toLowerCase() === personal) personalAccount()
    const expected = microsoft + "/" + String(tid).toLowerCase() + "/v2.0"
    if (!guid(tid) || !guid(oid) || tid.toLowerCase() === personal || iss !== expected ||
        payload(access).tid !== tid || payload(access).oid !== oid) throw new Error("Invalid customer identity.")
    const [header, body, signature] = id.split(".")
    const { alg, kid } = JSON.parse(Buffer.from(header, "base64url").toString())
    if (alg !== "RS256" || typeof kid !== "string" || !kid) throw new Error("Invalid signing key.")
    const response = await send(keys, { redirect: "error", signal: AbortSignal.timeout(10000) })
    if (!response.ok) throw new Error("Signing keys unavailable.")
    const jwk = (await response.json()).keys.find((key: JsonWebKey & { kid?: string; issuer?: string }) =>
      key.kid === kid && key.kty === "RSA" && key.use === "sig" && key.issuer?.replace("{tenantid}", tid.toLowerCase()) === expected)
    if (!jwk || !verify("RSA-SHA256", Buffer.from(header + "." + body),
      createPublicKey({ key: jwk, format: "jwk" }), Buffer.from(signature, "base64url")))
      throw new Error("Invalid customer signature.")
    metadata.issuer = expected
    return result
  }
}

export async function customerStatus(access: string, method: "POST" | "GET", send = fetch) {
  try {
    const response = await send(getPlatformApiUrl() + "/api/v1/customer-sign-in", {
      method, headers: { Authorization: "Bearer " + access }, cache: "no-store", redirect: "error", signal: AbortSignal.timeout(10000),
    })
    if (response.status === 401) {
      const problem = await response.json().catch(() => null)
      return problem?.code === "mfa_required" ? "mfa" as const : "denied" as const
    }
    if (response.ok) {
      const { status } = await response.json()
      if (status === "pending" || status === "approved" || status === "refused") return status as "pending" | "approved" | "refused"
    }
  } catch { /* Retry without showing provider details. */ }
  return "failed" as const
}

export function customerConfig(app: NonNullable<Awaited<ReturnType<typeof customerApp>>>, secure: boolean, send = fetch, problem: (state: "consent" | "mfa" | "denied" | "failed" | "account") => void = () => {}): NextAuthConfig {
  const root = process.env.AUTH_SECRET || process.env.NEXTAUTH_SECRET
  if (!root) throw new Error("Missing session secret.")
  const sessionKey = app.clientId + (app.generation ? ":" + app.generation : "")
  const scope = "openid profile email offline_access api://" + app.clientId + "/access_as_user"
  async function renew(access: string, refreshToken: string) {
    try {
      const response = await send(endpoint, {
        method: "POST", redirect: "error", signal: AbortSignal.timeout(10000),
        body: new URLSearchParams({ client_id: app.clientId, client_secret: app.clientSecret,
          grant_type: "refresh_token", refresh_token: refreshToken, scope }),
      })
      const data = await response.json()
      if (data.error === "invalid_client" && (response.status === 400 || response.status === 401)) return "invalid_client" as const
      if (["invalid_grant", "interaction_required", "login_required", "consent_required"].includes(data.error)) return "rejected" as const
      if (response.ok && data.access_token && data.expires_in > 0) {
        const previous = identity(access)
        const next = identity(data.access_token)
        if (previous.oid !== next.oid || previous.tid !== next.tid) return "mismatch" as const
        return { accessToken: data.access_token, accessTokenExpiresAt: Date.now() + data.expires_in * 1000,
          refreshToken: data.refresh_token ?? refreshToken }
      }
    } catch { /* Keep the session through a temporary outage. */ }
    return "outage" as const
  }
  return {
    basePath: "/api/customer-auth", trustHost: true, cookies: customerCookies(secure),
    secret: createHmac("sha256", root).update("customer:" + sessionKey).digest("base64url"),
    logger: { error() { console.warn("Customer authentication could not be completed.") } },
    pages: { error: "/customer-access", signIn: "/login" },
    providers: [{
      id: "customer", name: "Customer", type: "oidc", issuer: authority + "/v2.0", clientId: app.clientId, clientSecret: app.clientSecret,
      client: { token_endpoint_auth_method: "client_secret_post" },
      checks: ["pkce", "state", "nonce"], [customFetch]: customerFetch(send, () => problem("consent"), () => problem("account")),
      authorization: { url: authority + "/oauth2/v2.0/authorize", params: { scope, prompt: "select_account" } },
      profile(profile) {
        return { id: profile.oid, name: profile.name ?? profile.preferred_username, email: profile.preferred_username ?? profile.email }
      },
    }],
    events: {
      signOut(event) {
        if ("token" in event && event.token) forgetRefresh(sessionKey, event.token)
      },
    },
    callbacks: {
      redirect({ baseUrl, url }) {
        return baseUrl + authDestination(baseUrl, url, "organisation")
      },
      async jwt({ token, account, user }) {
        if (!account) return refreshCustomer(sessionKey, token, () => renew(String(token.accessToken), String(token.refreshToken)))
        if (!account.access_token || !account.expires_at) throw new Error("Incomplete sign-in.")
        const status = await customerStatus(account.access_token, "POST", send)
        if (status === "mfa" || status === "denied" || status === "failed") {
          problem(status)
          throw new Error("Customer sign-in could not be completed.")
        }
        return { name: user.name, email: user.email, accessToken: account.access_token,
          accessTokenExpiresAt: account.expires_at * 1000,
          refreshToken: status === "approved" ? account.refresh_token : undefined }
      },
      session({ session, token }) {
        return { expires: session.expires, kind: "customer" as const, accessToken: token.accessToken,
          error: token.error, user: { name: token.name, email: token.email, tid: payload(String(token.accessToken)).tid } }
      },
    },
  }
}
