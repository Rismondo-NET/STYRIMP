import { getPlatformApiUrl } from "@/lib/api"
import { proxyIntegration } from "@/lib/certificate-proxy"

export const dynamic = "force-dynamic"

export function GET(request: Request) {
  return proxyIntegration(request, getPlatformApiUrl())
}
