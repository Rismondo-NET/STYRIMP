import { NextRequest } from "next/server"
import { proxyClientSecrets } from "@/lib/client-secrets/proxy"

export const dynamic = "force-dynamic"

type RouteContext = { params: Promise<{ key: string }> }

export async function PUT(request: NextRequest, context: RouteContext) {
  return proxyClientSecrets(request, (await context.params).key)
}
