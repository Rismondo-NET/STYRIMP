import { NextRequest } from "next/server"
import { proxyToPlatformApi } from "@/lib/server-api"

export const dynamic = "force-dynamic"

export async function GET(request: NextRequest) {
  return proxyToPlatformApi(request, "/api/modules")
}
