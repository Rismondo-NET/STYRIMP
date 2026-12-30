import { withForwardedOrigin } from "@/lib/auth-origin"
import { clearOtherSession, endRefusedStaffSession } from "@/lib/customer-auth"
import { NextRequest } from "next/server"
import { handlers } from "@/lib/auth"

export const dynamic = "force-dynamic"

export async function GET(request: NextRequest) {
  const response = await handlers.GET(withForwardedOrigin(request))
  return request.nextUrl.pathname === "/api/auth/callback/azure-ad"
    ? endRefusedStaffSession(request, clearOtherSession(request, response, false)) : response
}
export const POST = (request: NextRequest) => handlers.POST(withForwardedOrigin(request))
