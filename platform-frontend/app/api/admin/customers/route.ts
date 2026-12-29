import { NextRequest } from "next/server"
import { proxyToPlatformApi } from "@/lib/server-api"

export const dynamic = "force-dynamic"

export async function GET(request: NextRequest) {
  return proxyToPlatformApi(request, "/api/admin/customers")
}

export async function POST(request: NextRequest) {
  return proxyToPlatformApi(request, "/api/admin/customers", {
    method: "POST",
    body: await request.text(),
  })
}
