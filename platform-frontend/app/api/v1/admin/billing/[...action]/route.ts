import { NextRequest, NextResponse } from "next/server"
import { safeAuth } from "@/lib/auth"
import { hasPartnerAdminRole, isSameOriginMutation } from "@/lib/client-secrets/access.mjs"
import { proxyToPlatformApi } from "@/lib/server-api"

type Context = { params: Promise<{ action: string[] }> }

async function proxy(request: NextRequest, context: Context) {
  const action = (await context.params).action.join("/")
  const estimate = /^customers\/[a-f0-9-]+\/requests\/[a-f0-9-]+\/estimate$/.test(action) && request.method === "GET"
  if (!estimate && !/^(recurring-sales|azure-costs\/sync(?:\/run)?|partner-invoices(?:\/(?:sync(?:\/run)?|unusual|[A-Za-z0-9][A-Za-z0-9_-]{0,79}(?:\/(?:csv|reconciliation))?))?|lists(?:\/[a-f0-9-]+\/(?:review|changes|activate))?|settings|customers(?:\/[a-f0-9-]+(?:\/estimate(?:-pdf|-options)?)?)?|region(?:\/impact)?|markup|uploads)$/.test(action))
    return new NextResponse(null, { status: 404 })
  if (action === "recurring-sales" && request.method !== "GET") return new NextResponse(null, { status: 405 })
  const path = `/api/v1/admin/billing/${action}${request.nextUrl.search}`
  if (request.method === "PUT" && action !== "azure-costs/sync" && action !== "partner-invoices/sync")
    return new NextResponse(null, { status: 405 })
  // Microsoft's invoices to the partner: reads, the setting and the manual start. Nothing else.
  const invoices = action.startsWith("partner-invoices")
  if (invoices && !(request.method === "GET" || (request.method === "PUT" && action === "partner-invoices/sync") ||
    (request.method === "POST" && action === "partner-invoices/sync/run")))
    return new NextResponse(null, { status: 405 })
  const options = estimate || action === "recurring-sales" || action.endsWith("/estimate-options") || action.startsWith("azure-costs/") || invoices
  if (request.method === "GET" && !options) return proxyToPlatformApi(request, path)
  const session = await safeAuth()
  // An ended session is not a missing right. The 401 opens the sign-in dialog and nothing is repeated.
  if (!session) return NextResponse.json({ message: "You are not signed in." }, { status: 401, headers: { "Cache-Control": "no-store" } })
  if (!hasPartnerAdminRole(session?.user?.roles))
    return NextResponse.json({ message: "Only a signed-in partner administrator can use this billing function." }, { status: 403 })
  if (request.method === "GET") {
    const prices = await proxyToPlatformApi(request, path)
    prices.headers.set("Cache-Control", "no-store")
    return prices
  }
  if (!isSameOriginMutation(request))
    return NextResponse.json({ message: "Only a signed-in partner administrator can change billing." }, { status: 403 })
  const upload = action === "uploads"
  const pdf = action.endsWith("/estimate-pdf")
  if (Number(request.headers.get("content-length")) > (upload ? 96 * 1024 * 1024 : pdf ? 128 * 1024 : 8192))
    return NextResponse.json({ message: "This file or request exceeds the size limit." }, { status: 413 })
  const response = await proxyToPlatformApi(request, path, {
    body: request.body,
    requestHeaders: upload ? { "X-File-Name": request.headers.get("X-File-Name") ?? "" } : {},
  })
  if (pdf || action.startsWith("azure-costs/") || invoices) response.headers.set("Cache-Control", "no-store")
  return response
}

export const GET = proxy
export const POST = proxy
export const PUT = proxy
