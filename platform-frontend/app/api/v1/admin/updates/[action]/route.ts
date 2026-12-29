import { apiPath } from "@/lib/proxy-path"
import { NextRequest, NextResponse } from "next/server"
import { safeAuth } from "@/lib/auth"
import { hasPartnerAdminRole, isSameOriginMutation } from "@/lib/client-secrets/access.mjs"
import { proxyToPlatformApi } from "@/lib/server-api"

export async function POST(request: NextRequest, context: { params: Promise<{ action: string }> }) {
  const { action } = await context.params
  const session = await safeAuth()
  if (!session) return NextResponse.json({ message: "Sign in again to continue." }, { status: 401 })
  if (!hasPartnerAdminRole(session.user?.roles) || !isSameOriginMutation(request))
    return NextResponse.json({ message: "Reload the console and sign in as a partner administrator." }, { status: 403 })
  if (action === "schedule") return proxyToPlatformApi(request, "/api/v1/admin/updates/schedule")
  if (!["check", "prepare", "install", "cancel", "source"].includes(action))
    return NextResponse.json({ message: "Choose an update action." }, { status: 400 })
  const reader = request.body?.getReader()
  if (!reader) return NextResponse.json({ message: "Send the update request as JSON." }, { status: 400 })
  const chunks: Uint8Array[] = []
  let length = 0
  for (;;) {
    const { done, value } = await reader.read()
    if (done) break
    length += value.byteLength
    if (length > 4096) {
      await reader.cancel()
      return NextResponse.json({ message: "The update request is too large." }, { status: 413 })
    }
    chunks.push(value)
  }
  const response = await proxyToPlatformApi(request, apiPath`/api/v1/admin/updates/${action}`, { body: Buffer.concat(chunks) })
  response.headers.set("Cache-Control", "no-store")
  return response
}
