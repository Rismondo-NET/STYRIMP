import { NextRequest } from "next/server"
import { handlers } from "@/lib/auth"

export const dynamic = "force-dynamic"

// Next.js builds request.url from its own listen address (0.0.0.0:3000 in the container). Rebuild the origin
// from the host the browser used, as forwarded by the reverse proxy, so sign-in redirects work for every host
// name the proxy serves (the console host name and an application proxy external host name). The reverse
// proxy only forwards configured host names. AUTH_URL / NEXTAUTH_URL, when set, still take precedence.
function withForwardedOrigin(request: NextRequest) {
  const host = (request.headers.get("x-forwarded-host") ?? request.headers.get("host"))?.split(",")[0].trim()
  if (!host) {
    return request
  }

  const protocol = request.headers.get("x-forwarded-proto")?.split(",")[0].trim() ?? request.nextUrl.protocol.replace(":", "")
  const { href, origin } = request.nextUrl
  return new NextRequest(href.replace(origin, `${protocol}://${host}`), request)
}

export const GET = (request: NextRequest) => handlers.GET(withForwardedOrigin(request))
export const POST = (request: NextRequest) => handlers.POST(withForwardedOrigin(request))
