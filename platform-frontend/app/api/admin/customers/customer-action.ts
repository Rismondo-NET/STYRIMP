import { NextRequest, NextResponse } from "next/server"
import { safeAuth } from "@/lib/auth"
import { canProxySettings } from "@/lib/settings-access"
import { proxyToPlatformApi } from "@/lib/server-api"

export async function customerAction(request: NextRequest, path: string) {
  const session = await safeAuth()
  // An ended session is not a missing right. The 401 opens the sign-in dialog and nothing is repeated.
  if (!session) return NextResponse.json({ message: "You are not signed in." }, { status: 401, headers: { "Cache-Control": "no-store" } })
  if (!canProxySettings(request, "POST", session?.user?.roles))
    return NextResponse.json({ message: "Sign in as a partner administrator and reload the console." }, { status: 403 })
  return proxyToPlatformApi(request, path, { method: "POST" })
}
