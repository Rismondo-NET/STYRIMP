import { NextRequest, NextResponse } from "next/server"
import { safeAuth } from "@/lib/auth"
import { proxyToPlatformApi } from "@/lib/server-api"
import { hasPartnerAdminRole, isSameOriginMutation } from "@/lib/client-secrets/access.mjs"

const MAX_BODY_BYTES = 32768

function jsonError(status: number, message: string) {
  return NextResponse.json({ message }, { status, headers: { "Cache-Control": "no-store" } })
}

export async function proxyClientSecrets(request: NextRequest, key?: string) {
  const session = await safeAuth()
  if (!session) return jsonError(401, "You are not signed in.")
  if (!hasPartnerAdminRole(session.user?.roles)) {
    return jsonError(403, "Only partner administrators can manage client secrets.")
  }
  if (request.method === "PUT") {
    if (!isSameOriginMutation(request)) return jsonError(403, "The request origin could not be verified. Reload the console and try again.")
    if (!["AZURE_AD_CLIENT_SECRET", "PARTNER_CENTER_CLIENT_SECRET", "CUSTOMER_PORTAL_CLIENT_SECRET"].includes(key ?? "")) {
      return jsonError(400, "Choose a supported application secret.")
    }
    if (request.headers.get("content-type")?.split(";")[0].trim() !== "application/json") {
      return jsonError(415, "Send the replacement as JSON.")
    }
    const reader = request.body?.getReader()
    if (!reader) return jsonError(400, "Enter a replacement secret and its expiry date.")
    const chunks: Uint8Array[] = []
    let length = 0
    try {
      while (true) {
        const { done, value } = await reader.read()
        if (done) break
        length += value.byteLength
        if (length > MAX_BODY_BYTES) {
          await reader.cancel()
          return jsonError(413, "The replacement request is too large.")
        }
        chunks.push(value)
      }
    } finally {
      reader.releaseLock()
    }
    const body = Buffer.concat(chunks)
    const response = await proxyToPlatformApi(request, `/api/v1/admin/client-secrets/${key}`, { body })
    response.headers.set("Cache-Control", "no-store")
    return response
  }
  const access = request.nextUrl.searchParams.get("access") === "true" ? "?access=true" : ""
  const response = await proxyToPlatformApi(request, "/api/v1/admin/client-secrets" + access)
  response.headers.set("Cache-Control", "no-store")
  return response
}
