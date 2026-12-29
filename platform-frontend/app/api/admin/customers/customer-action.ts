import { NextRequest, NextResponse } from "next/server"
import { safeAuth } from "@/lib/auth"
import { canProxySettings } from "@/lib/settings-access"
import { proxyToPlatformApi } from "@/lib/server-api"

export async function customerAction(request: NextRequest, path: string) {
  const session = await safeAuth()
  if (!canProxySettings(request, "POST", session?.user?.roles))
    return NextResponse.json({ message: "Sign in as a partner administrator and reload the console." }, { status: 403 })
  return proxyToPlatformApi(request, path, { method: "POST" })
}
