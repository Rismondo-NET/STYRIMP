import { apiPath } from "@/lib/proxy-path"
import { NextRequest } from "next/server"
import { proxyToPlatformApi } from "@/lib/server-api"

export const dynamic = "force-dynamic"

type RouteContext = {
  params: Promise<{ id: string; userId: string }>
}

export async function POST(request: NextRequest, context: RouteContext) {
  const { id, userId } = await context.params
  return proxyToPlatformApi(request, apiPath`/api/admin/customers/${id}/users/${userId}/role`, {
    method: "POST",
    body: await request.text(),
  })
}
