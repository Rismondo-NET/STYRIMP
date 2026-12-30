import { accountMethod } from "./account-method"
import { endedMessage, signInEnded } from "./session-ended"
import { hasOnlyKnownRoles } from "./roles"
import { requirePageSession } from "./page-session"
import { redirect } from "next/navigation"
import type { MeResponse } from "@/types/modules"
import { headers } from "next/headers"

export class InternalApiError extends Error {
  status: number
  code?: string
  /** The Retry-After header of the answer, when Partner Center asked to wait. */
  retryAfter: string | null

  constructor(status: number, message: string, retryAfter: string | null = null) {
    super(message)
    this.status = status
    this.retryAfter = retryAfter
    this.name = "InternalApiError"
  }
}

// Server-side calls go to this Next.js server over loopback, never back out through the public URL
// (which may use a certificate Node does not trust, or sit behind Entra application proxy).
const loopbackOrigin = `http://127.0.0.1:${process.env.PORT || "3000"}`

export async function fetchInternalJson<T>(path: string): Promise<T> {
  const headerList = await headers()
  const host = headerList.get("x-forwarded-host") ?? headerList.get("host") ?? ""
  const protocol = headerList.get("x-forwarded-proto") ?? (host.includes("localhost") ? "http" : "https")

  // The original host and scheme select the same Auth.js session cookie the browser sent.
  const response = await fetch(`${loopbackOrigin}${path}`, {
    headers: {
      cookie: headerList.get("cookie") ?? "",
      "x-forwarded-host": host,
      "x-styrimp-portal": headerList.get("x-styrimp-portal") ?? "",
      "x-forwarded-proto": protocol,
    },
    cache: "no-store",
    redirect: "manual",
  })

  if (signInEnded(response)) throw new InternalApiError(401, endedMessage)
  if (!response.ok) {
    let code: string | undefined
    let message = `Request to ${path} failed with ${response.status}.`

    try {
      const data = await response.json()
      if (typeof data?.error?.code === "string") code = data.error.code
      if (data && typeof data.message === "string" && data.message.length > 0) {
        message = data.message
      }
    } catch {
      // Ignore invalid JSON error bodies and keep generic message.
    }

    const error = new InternalApiError(response.status, message, response.headers.get("retry-after"))
    error.code = code
    throw error
  }

  return response.json() as Promise<T>
}

// A successful sync must also give access to /api/me before returning to the dashboard.
export async function readMe() {
  try {
    return await fetchInternalJson<MeResponse>("/api/me")
  } catch (error) {
    if (error instanceof InternalApiError && (error.status === 401 || error.status === 403)) return null
    throw error
  }
}

export async function loadMe() {
  const me = await readMe()
  if (!me) redirect("/signed-in")
  return { ...me, accountMethod: accountMethod(false, me.customerId, me.homeTenantId, process.env.AZURE_AD_TENANT_ID) }
}


// Existing guests and staff still need valid token roles. Organisation accounts
// get their rights only from the same API record used to render the page.
export async function portalAccess() {
  const session = await requirePageSession("customer")
  if (session.kind !== "customer") {
    const roles = session.user?.roles ?? []
    if (!hasOnlyKnownRoles(roles)) redirect("/role-required")
    return { me: await loadMe(), roles }
  }
  const me = await readMe().catch(() => undefined)
  if (me === undefined || session.error) redirect("/customer-access?error=check")
  if (!me) redirect("/customer-access")
  if (!me.customerId || !hasOnlyKnownRoles(me.roles) || me.roles.some(role => role.startsWith("Partner.")))
    redirect("/customer-access?error=check")
  return { me: { ...me, organisationAccount: true, accountMethod: accountMethod(true, me.customerId, me.homeTenantId) }, roles: me.roles }
}
