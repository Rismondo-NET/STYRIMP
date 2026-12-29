import { proxyToPlatformApi } from "@/lib/server-api"
import { NextRequest } from "next/server"

export async function GET(request: NextRequest) {
  return proxyToPlatformApi(request, "/api/v1/admin/licenses/export" + request.nextUrl.search)
}
