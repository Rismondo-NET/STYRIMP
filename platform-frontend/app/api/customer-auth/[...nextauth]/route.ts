import NextAuth from "next-auth"
import type { NextRequest } from "next/server"
import { withForwardedOrigin } from "@/lib/auth-origin"
import { clearOtherSession, customerApp, customerConfig, needsConsent } from "@/lib/customer-auth"

async function handle(request: NextRequest) {
  const app = customerApp()
  const path = request.nextUrl.pathname
  const callback = path === "/api/customer-auth/callback/customer"
  const get = request.method === "GET"
  // Keep the session endpoint server-only. Browser forms need only CSRF and the two actions.
  if (!app || (get ? !callback && path !== "/api/customer-auth/csrf"
    : !["/api/customer-auth/signin/customer", "/api/customer-auth/signout"].includes(path)))
    return new Response(null, { status: 404 })
  const forwarded = withForwardedOrigin(request)
  let consent = false
  const { handlers } = NextAuth(customerConfig(app, forwarded.nextUrl.protocol === "https:", fetch, () => { consent = true }))
  if (!get) {
    if (request.nextUrl.search) return new Response(null, { status: 400 })
    return handlers.POST(forwarded)
  }
  const response = await handlers.GET(forwarded)
  if (!callback) return response
  const params = request.nextUrl.searchParams
  if (consent || needsConsent(params.get("error"), params.get("error_description")))
    return Response.redirect(new URL("/customer-access?error=consent", forwarded.url), 303)
  return clearOtherSession(request, response, true)
}

export { handle as GET, handle as POST }
