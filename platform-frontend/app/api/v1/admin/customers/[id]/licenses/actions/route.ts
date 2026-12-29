import { proxyToPlatformApi } from "@/lib/server-api"
import { apiPath } from "@/lib/proxy-path"
import { NextRequest } from "next/server"

type RouteContext = {
  params: Promise<{
    id: string
  }>
}

export async function GET(request: NextRequest, context: RouteContext) {
  const { id } = await context.params
  return proxyToPlatformApi(request, apiPath`/api/v1/admin/customers/${id}/licenses/actions`)
}

export async function POST(request: NextRequest, context: RouteContext) {
  const { id } = await context.params
  return proxyToPlatformApi(request, apiPath`/api/v1/admin/customers/${id}/licenses/actions`)
}
