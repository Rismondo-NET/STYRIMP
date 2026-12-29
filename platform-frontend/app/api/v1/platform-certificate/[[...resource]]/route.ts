import { getPlatformApiUrl } from "@/lib/api"
import { proxyCertificate } from "@/lib/certificate-proxy"

export const dynamic = "force-dynamic"

export function GET(request: Request) {
  return proxyCertificate(request, getPlatformApiUrl())
}

export const POST = GET
