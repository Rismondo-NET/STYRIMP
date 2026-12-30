import { withForwardedOrigin } from "@/lib/auth-origin"
import { clearOtherSession, endRefusedStaffSession } from "@/lib/customer-auth"
import { NextRequest } from "next/server"
import { trialCallback } from "@/lib/msp-trial"
import { handlers, safeAuth } from "@/lib/auth"

export const dynamic = "force-dynamic"

export async function GET(request: NextRequest) {
  const forwarded = withForwardedOrigin(request)
  const trial = await trialCallback(forwarded, safeAuth)
  if (trial) return trial
  const response = await handlers.GET(forwarded)
  return request.nextUrl.pathname === "/api/auth/callback/azure-ad"
    ? endRefusedStaffSession(request, clearOtherSession(request, response, false)) : response
}
export const POST = (request: NextRequest) => handlers.POST(withForwardedOrigin(request))
