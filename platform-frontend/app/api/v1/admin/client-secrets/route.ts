import { NextRequest } from "next/server"
import { proxyClientSecrets } from "@/lib/client-secrets/proxy"

export const dynamic = "force-dynamic"

export async function GET(request: NextRequest) {
  return proxyClientSecrets(request)
}
