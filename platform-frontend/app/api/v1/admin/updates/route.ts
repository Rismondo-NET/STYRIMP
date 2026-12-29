import { NextRequest } from "next/server"
import { proxyToPlatformApi } from "@/lib/server-api"

export async function GET(request: NextRequest) {
  const response = await proxyToPlatformApi(request, "/api/v1/admin/updates")
  response.headers.set("Cache-Control", "no-store")
  return response
}
