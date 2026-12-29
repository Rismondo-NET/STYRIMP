import { ADMIN_PREFIX } from "@/lib/navigation"
import { forwardedAddress } from "@/lib/admin-forward"

// Page addresses of the console used to start with /admin. Old bookmarks and mails still arrive here.
function forward(request: Request) {
  return new Response(null, { status: 307, headers: { location: forwardedAddress(request.url, ADMIN_PREFIX) } })
}

export const GET = forward
export const HEAD = forward
