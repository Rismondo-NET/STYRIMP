import NextAuth from "next-auth"
import type { NextRequest } from "next/server"
import { withForwardedOrigin } from "@/lib/auth-origin"
import { clearOtherSession, customerApp, customerConfig, customerCookies, needsConsent } from "@/lib/customer-auth"

async function handle(request: NextRequest) {
  const app = await customerApp()
  const path = request.nextUrl.pathname
  const callback = path === "/api/customer-auth/callback/customer"
  const get = request.method === "GET"
  // Keep the session endpoint server-only. Browser forms need only CSRF and the two actions.
  if (!app || (get ? !callback && path !== "/api/customer-auth/csrf"
    : !["/api/customer-auth/signin/customer", "/api/customer-auth/signout"].includes(path)))
    return new Response(null, { status: 404 })
  const forwarded = withForwardedOrigin(request)
  // Microsoft returns here after an administrator approved the app for an organisation. Nobody is signed in by that.
  if (callback && request.nextUrl.searchParams.get("admin_consent")?.toLowerCase() === "true" && !request.nextUrl.searchParams.has("code"))
    return new Response(null, { status: 303, headers: { Location: new URL("/login", forwarded.url).href } })
  const secure = forwarded.nextUrl.protocol === "https:"
  let problem: string | undefined
  // Each request needs its own NextAuth instance because discovery metadata changes with the tenant.
  const { handlers } = NextAuth(customerConfig(app, secure, fetch, state => { problem = state }))
  if (!get) {
    if (request.nextUrl.search) return new Response(null, { status: 400 })
    return handlers.POST(forwarded)
  }
  const response = await handlers.GET(forwarded)
  if (!callback) return response
  const params = request.nextUrl.searchParams
  if (needsConsent(params.get("error"), params.get("error_description"))) problem = "consent"
  if (problem) {
    const headers = new Headers({ Location: new URL("/customer-access?error=" + problem, forwarded.url).href })
    for (const line of response.headers.getSetCookie()) headers.append("Set-Cookie", line)
    // Auth.js may drop its cleanup cookies when the provider returns an error.
    const cookies = customerCookies(secure)
    for (const cookie of [cookies.state, cookies.nonce, cookies.pkceCodeVerifier])
      headers.append("Set-Cookie", cookie.name + "=; Max-Age=0; Path=/; HttpOnly; SameSite=Lax" + (secure ? "; Secure" : ""))
    return new Response(null, { status: 303, headers })
  }
  return clearOtherSession(request, response, true)
}

export { handle as GET, handle as POST }
