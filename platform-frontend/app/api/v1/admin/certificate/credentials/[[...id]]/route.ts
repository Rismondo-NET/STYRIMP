import { NextRequest, NextResponse } from "next/server"
import { safeAuth } from "@/lib/auth"
import { hasPartnerAdminRole, isSameOriginMutation } from "@/lib/client-secrets/access.mjs"
import { proxyToPlatformApi } from "@/lib/server-api"

const path = "/api/v1/admin/certificate/credentials"

export async function POST(request: NextRequest) {
  const session = await safeAuth()
  // An ended session is not a missing right. The 401 opens the sign-in dialog and nothing is repeated.
  if (!session) return NextResponse.json({ message: "You are not signed in." }, { status: 401, headers: { "Cache-Control": "no-store" } })
  if (!hasPartnerAdminRole(session?.user?.roles) || (request.method !== "GET" && !isSameOriginMutation(request)))
    return NextResponse.json({ message: "Reload the console and sign in as a partner administrator." }, { status: 403 })
  const url = request.nextUrl.pathname
  if (!((request.method === "GET" || request.method === "POST") && url === path) &&
      !(request.method === "DELETE" && url.startsWith(path + "/") && /^[a-f0-9-]{36}(\/record)?$/.test(url.slice(path.length + 1))))
    return NextResponse.json({ message: "Choose a certificate credential." }, { status: 404 })
  const response = await proxyToPlatformApi(request, url)
  response.headers.set("Cache-Control", "no-store")
  return response
}

export const GET = POST
export const DELETE = POST
