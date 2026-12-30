import { Auth, customFetch, skipCSRFCheck, type AuthConfig } from "@auth/core"
import { decode, encode } from "@auth/core/jwt"
import { createHash, createHmac } from "node:crypto"
import { customerCookies } from "./customer-auth.ts"
import { getPlatformApiUrl } from "./api.ts"
import { hasPartnerAdminRole, isSameOriginMutation } from "./client-secrets/access.mjs"
import { readTrialPair, type StaffApp } from "./client-secrets/store.mjs"
import { readSettingsBody } from "./settings-access.ts"

const ticketName = "__Host-msp-trial.ticket"
const statusPath = "/msp/settings/client-secrets"
const callback = "/api/auth/callback/azure-ad"
const ttl = 900
const noStore = { "Cache-Control": "no-store" }
const stateHash = (state: string) => createHash("sha256").update(state).digest("base64url")
type Session = { kind?: string; accessToken?: string; user?: { roles?: string[] } } | null
type GetSession = () => Promise<Session>
type Ticket = { ticket: string; clientId: string; target: string }
type Dependencies = { send?: typeof fetch; pair?: typeof readTrialPair }

function key() {
  const root = process.env.AUTH_SECRET || process.env.NEXTAUTH_SECRET
  if (!root) throw new Error("Missing session secret.")
  return createHmac("sha256", root).update("msp-trial:v1").digest("base64url")
}

function config(app: StaffApp, send: typeof fetch, complete: (result: object) => Promise<void>): AuthConfig {
  const tenant = process.env.AZURE_AD_TENANT_ID
  if (!tenant) throw new Error("Missing partner directory.")
  return {
    secret: key(), basePath: "/api/auth", trustHost: true,
    // This private instance receives only a server-built POST after the same-origin check.
    skipCSRFCheck, cookies: customerCookies(true, "msp-trial"),
    logger: { error() {}, warn() {}, debug() {} },
    providers: [{
      id: "azure-ad", name: "Staff trial", type: "oidc",
      issuer: "https://login.microsoftonline.com/" + tenant + "/v2.0",
      clientId: app.clientId, clientSecret: app.clientSecret, checks: ["pkce", "state", "nonce"],
      authorization: { params: { scope: "openid profile email offline_access api://" + app.clientId + "/access_as_user", prompt: "login" } },
      [customFetch]: (url, init) => send(url, { ...init, redirect: "error", signal: AbortSignal.timeout(15000) }),
    }],
    callbacks: {
      async signIn({ account }) {
        await complete(account?.access_token && account.refresh_token ? { token: account.access_token } : { error: "Refresh" })
        return statusPath
      },
      async jwt() { throw new Error("A trial cannot create a session.") },
      redirect({ baseUrl }) { return baseUrl + statusPath },
    },
  }
}

async function exchange(send: typeof fetch, bearer: string, step: string, body: object) {
  return send(getPlatformApiUrl() + "/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/app/" + step, {
    method: "POST", cache: "no-store", redirect: "error", signal: AbortSignal.timeout(45000),
    headers: { Authorization: "Bearer " + bearer, "Content-Type": "application/json" }, body: JSON.stringify(body),
  })
}

function staff(session: Session) {
  return session?.kind === "partner" && hasPartnerAdminRole(session.user?.roles) && session.accessToken
}

export async function beginTrial(request: Request, session: GetSession, { send = fetch, pair = readTrialPair }: Dependencies = {}) {
  const fail = (status: number) => Response.json({ message: "Could not start the trial. Reload App registrations and check the prepared app." }, { status, headers: noStore })
  if (request.method !== "POST" || request.headers.get("x-styrimp-portal") === "customer" || !isSameOriginMutation(request)) return fail(403)
  try {
    const bearer = staff(await session())
    if (!bearer) return fail(403)
    const bytes = await readSettingsBody(request, 4096)
    if (!bytes) return fail(413)
    const { expectedRevision } = JSON.parse(bytes.toString())
    if (typeof expectedRevision !== "string") return fail(400)
    const start = await exchange(send, bearer, "trial", { expectedRevision })
    if (!start.ok) return fail(start.status)
    const { ticket, target, clientId }: Ticket = await start.json()
    const app = await pair(clientId, target)
    const origin = new URL(request.url).origin
    const auth = await Auth(new Request(origin + "/api/auth/signin/azure-ad", {
      method: "POST", body: new URLSearchParams({ callbackUrl: origin + statusPath }),
    }), config(app, send, async () => { throw new Error("Unexpected callback.") }))
    const address = new URL(auth.headers.get("location") ?? "")
    const state = address.searchParams.get("state")
    if (address.origin !== "https://login.microsoftonline.com" || !state ||
      address.searchParams.get("redirect_uri") !== origin + callback) return fail(502)
    const cookie = await encode({ secret: key(), salt: ticketName, maxAge: ttl,
      token: { ticket, clientId, target, hash: stateHash(state) } })
    const response = Response.json({ url: address.href }, { headers: noStore })
    for (const line of auth.headers.getSetCookie()) {
      if (line.startsWith("__Host-msp-trial.")) response.headers.append("Set-Cookie", line + "; Max-Age=900")
    }
    response.headers.append("Set-Cookie", ticketName + "=" + cookie + "; Max-Age=900; Path=/; HttpOnly; Secure; SameSite=Lax")
    return response
  } catch { return fail(503) }
}

export async function trialCallback(request: Request, session: GetSession, { send = fetch, pair = readTrialPair }: Dependencies = {}) {
  const url = new URL(request.url)
  const state = url.searchParams.get("state")
  const cookie = request.headers.get("cookie")?.split(";").map(c => c.trim()).find(c => c.startsWith(ticketName + "="))
  if (url.pathname !== callback || !state || !cookie || request.headers.get("x-styrimp-portal") === "customer") return null
  try {
    if (!(await decode({ secret: key(), salt: "encodedState", token: state }))?.random) return null
  } catch { return null }

  // Never send a trial response through the normal handler, including on cancellation.
  const redirect = (path: string) => {
    const response = new Response(null, { status: 303, headers: { ...noStore, Location: url.origin + path, "Referrer-Policy": "no-referrer" } })
    for (const name of [ticketName, ...Object.values(customerCookies(true, "msp-trial")).map(item => item.name)])
      response.headers.append("Set-Cookie", name + "=; Max-Age=0; Path=/; HttpOnly; Secure; SameSite=Lax")
    return response
  }
  try {
    const data = await decode({ secret: key(), salt: ticketName, token: cookie.slice(ticketName.length + 1) })
    if (data?.hash !== stateHash(state) || typeof data.clientId !== "string" || typeof data.target !== "string" ||
        typeof data.ticket !== "string") return redirect(statusPath + "?trial=failed")
    const bearer = staff(await session())
    if (!bearer) return redirect("/msp/login?error=TrialSession")
    const app = await pair(data.clientId, data.target)
    let submitted = false
    let outcome = "failed"
    const complete = async (result: object) => {
      submitted = true
      const response = await exchange(send, bearer, "trial-result", { ticket: data.ticket, ...result })
      if (response.status === 401) outcome = "expired"
      else if (response.ok && (await response.json()).passed) outcome = "passed"
    }
    await Auth(request, config(app, send, complete))
    if (!submitted) await complete({ error: "Microsoft" })
    return redirect(outcome === "expired" ? "/msp/login?error=TrialSession" : statusPath + "?trial=" + outcome)
  } catch { return redirect(statusPath + "?trial=failed") }
}
