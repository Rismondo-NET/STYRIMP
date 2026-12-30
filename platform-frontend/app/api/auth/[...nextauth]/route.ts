import { withForwardedOrigin } from "@/lib/auth-origin"
import { clearOtherSession, endRefusedStaffSession } from "@/lib/customer-auth"
import { NextRequest } from "next/server"
import { trialCallback } from "@/lib/msp-trial"
import { MspRollbackPendingError } from "@/lib/client-secrets/store.mjs"
import { staffLogin } from "@/lib/sign-in-return"
import { handlers, safeAuth } from "@/lib/auth"

export const dynamic = "force-dynamic"

async function staffHandler(request: NextRequest, method: "GET" | "POST") {
  try {
    return await handlers[method](request)
  } catch (error) {
    if (!(error instanceof MspRollbackPendingError)) throw error
    const headers = { "Cache-Control": "no-store" }
    const path = request.nextUrl.pathname
    if (path === "/api/auth/session") return Response.json(null, { headers })
    if (path === "/api/auth/providers" || path === "/api/auth/csrf") return Response.json({}, { headers })
    const url = new URL(staffLogin, request.url).href
    if (request.headers.has("X-Auth-Return-Redirect")) return Response.json({ url }, { headers })
    return new Response(null, { status: 303, headers: { ...headers, Location: url, "Referrer-Policy": "no-referrer" } })
  }
}

export async function GET(request: NextRequest) {
  const forwarded = withForwardedOrigin(request)
  const trial = await trialCallback(forwarded, safeAuth)
  if (trial) return trial
  const response = await staffHandler(forwarded, "GET")
  return request.nextUrl.pathname === "/api/auth/callback/azure-ad"
    ? endRefusedStaffSession(request, clearOtherSession(request, response, false)) : response
}
export const POST = (request: NextRequest) => staffHandler(withForwardedOrigin(request), "POST")
