import { apiPath } from "@/lib/proxy-path"
import { NextRequest } from "next/server"
import { proxyToPlatformApi } from "@/lib/server-api"

export const dynamic = "force-dynamic"

type RouteContext = {
  params: Promise<{ id: string }>
}

export async function POST(request: NextRequest, context: RouteContext) {
  const { id } = await context.params
  return proxyToPlatformApi(request, apiPath`/api/admin/customers/${id}/autopilot-partner-center-sync/run`, {
    method: "POST",
  })
}
