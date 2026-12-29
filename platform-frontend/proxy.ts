import { NextResponse, type NextRequest } from "next/server"
import { ADMIN_PREFIX } from "./lib/navigation"
import { returnAddress } from "./lib/sign-in-return"

// Server components have no request URL. Overwrite this request-only hint even for invalid paths.
export function proxy(request: NextRequest) {
  const { pathname, search } = request.nextUrl
  const staff = pathname === ADMIN_PREFIX || pathname.startsWith(ADMIN_PREFIX + "/")
  if (staff && request.headers.get("x-styrimp-portal") === "customer") return new NextResponse(null, { status: 404 })
  const headers = new Headers(request.headers)
  headers.set("x-styrimp-page", returnAddress(pathname + search, staff ? "admin" : "customer") ?? "")
  return NextResponse.next({ request: { headers } })
}

export const config = { matcher: "/((?!api/|_next/|preview/|.*\\..*).*)" }
