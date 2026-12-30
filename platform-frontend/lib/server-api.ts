import { canManagePortalModules } from "@/lib/roles"
import { NextRequest, NextResponse } from "next/server"
import { canProxySettings, readSettingsBody, settingsLimit } from "@/lib/settings-access"
import { isApiPath, isCustomerModulesPath, isFlytimpPath } from "@/lib/proxy-path"
import { isSameOriginMutation } from "@/lib/client-secrets/access.mjs"
import { safeAuth } from "@/lib/auth"
import { getPlatformApiUrl } from "@/lib/api"
import { quotationLimit } from "@/lib/quotations"
import { canProxyNotifications, canProxySilenced, isSilencedPath, notificationLimit } from "@/lib/notification-access"

type ProxyOptions = {
  method?: string
  body?: BodyInit | null
  path?: string
  requestHeaders?: HeadersInit
}

async function readRequestBody(request: NextRequest, overrideBody?: BodyInit | null) {
  if (overrideBody !== undefined) {
    return overrideBody
  }

  if (request.method === "GET" || request.method === "HEAD") {
    return undefined
  }

  const body = await request.arrayBuffer()
  return body.byteLength > 0 ? body : undefined
}

function buildForwardHeaders(
  bearerToken: string,
  request: NextRequest,
  options?: ProxyOptions,
  hasBody?: boolean,
) {
  const headers = new Headers(options?.requestHeaders)
  headers.set("Authorization", `Bearer ${bearerToken}`)

  const accept = request.headers.get("accept")
  if (accept && !headers.has("accept")) {
    headers.set("accept", accept)
  }

  const contentType = headers.get("content-type") ?? request.headers.get("content-type")
  if (contentType && hasBody) {
    headers.set("content-type", contentType)
  } else {
    headers.delete("content-type")
  }

  return headers
}

function buildResponseHeaders(response: Response) {
  const headers = new Headers()
  if (response.headers.get("cache-control")?.split(",").some(value => value.trim().toLowerCase() === "no-store"))
    headers.set("Cache-Control", "no-store")

  for (const name of ["content-type", "content-disposition", "retry-after", "x-content-type-options"]) {
    const value = response.headers.get(name)
    if (value) {
      headers.set(name, value)
    }
  }

  return headers
}

export async function proxyToPlatformApi(
  request: NextRequest,
  path: string,
  options?: ProxyOptions,
) {
  if (!isApiPath(options?.path ?? path))
    return NextResponse.json({ message: "Use the original console link and try again." },
      { status: 403, headers: { "Cache-Control": "no-store" } })
  const session = await safeAuth()
  const bearerToken = session?.accessToken
  const pathname = (options?.path ?? path).split("?", 1)[0]
  // Only the server-side trial callback may exchange tickets and proposed app tokens.
  if (/^\/api\/v1\/admin\/client-secrets\/[^/]+\/app\/trial(?:-result)?\/?$/i.test(decodeURIComponent(pathname)))
    return new NextResponse(null, { status: 404 })
  if (/^\/api\/v1\/customer-sign-in\/?$/i.test(pathname)) return new NextResponse(null, { status: 404 })
  if (session?.kind === "customer" && /^\/api\/(?:v1\/)?admin(?:\/|$)/i.test(pathname))
    return new NextResponse(null, { status: 403 })
  const url = `${getPlatformApiUrl()}${options?.path ?? path}`
  const discovery = /^\/api\/v1\/admin\/customers\/partner-center(?:\/page)?\/?$/i.test(new URL(url).pathname)
  const notifications = notificationLimit(url)
  const silenced = isSilencedPath(url)
  const modules = isCustomerModulesPath(options?.path ?? path)

  if (!bearerToken) {
    return NextResponse.json({ message: "You are not signed in." }, { status: 401, headers: { "Cache-Control": "no-store" } })
  }

  const method = options?.method || request.method
  if (method !== "GET" && method !== "HEAD" && !isSameOriginMutation(request))
    return NextResponse.json({ message: "The request origin could not be verified. Reload the console and try again." },
      { status: 403, headers: { "Cache-Control": "no-store" } })
  let moduleRoles = session?.user?.roles
  if (modules && session?.kind === "customer") {
    const unavailable = (status: number) => new NextResponse(null, {
      status: status === 401 || status === 403 ? status : 503, headers: { "Cache-Control": "no-store" },
    })
    try {
      const me = await fetch(getPlatformApiUrl() + "/api/me", { headers: { Authorization: "Bearer " + bearerToken },
        cache: "no-store", redirect: "error", signal: AbortSignal.timeout(10000) })
      if (!me.ok) return unavailable(me.status)
      moduleRoles = (await me.json()).roles
      if (!Array.isArray(moduleRoles)) return unavailable(503)
    } catch {
      return unavailable(503)
    }
  }
  if (modules && (!canManagePortalModules(moduleRoles) || !["GET", "PUT"].includes(method)))
    return NextResponse.json({ message: "Sign in as a customer administrator to manage portal modules." },
      { status: 403, headers: { "Cache-Control": "no-store" } })
  if (discovery && (method !== "GET" || !session?.user?.roles?.includes("Partner.Admin")))
    return NextResponse.json({ message: "Only partner administrators can list Partner Center customers." },
      { status: 403, headers: { "Cache-Control": "no-store" } })
  if (notifications && !canProxyNotifications(request, method, session?.user?.roles))
    return NextResponse.json({ message: "Reload the console and sign in as a partner administrator." },
      { status: 403, headers: { "Cache-Control": "no-store" } })
  if (silenced && !canProxySilenced(request, method))
    return NextResponse.json({ message: "Reload the page and change your alerts there." },
      { status: 403, headers: { "Cache-Control": "no-store" } })
  const limit = settingsLimit(url)
  if (limit && !canProxySettings(request, method, session?.user?.roles))
    return NextResponse.json({ message: "Reload the console and sign in as a partner administrator." },
      { status: 403, headers: { "Cache-Control": "no-store" } })
  const software = isFlytimpPath(options?.path ?? path) || /\/(software|flytimp(?:\/(?:refresh|test))?)\/?$/i.test(new URL(url).pathname)
  const accounting = /^\/api\/v1\/admin\/accounting(?:\/|$)/i.test(pathname)
  if (accounting && !session?.user?.roles?.includes("Partner.Admin"))
    return NextResponse.json({ message: "Sign in as a partner administrator." }, { status: 403, headers: { "Cache-Control": "no-store" } })
  const bodyLimit = quotationLimit(pathname) || (software || accounting ? 8192 : 0) || limit || notifications || (modules ? 4096 : 0) || (silenced ? 128 * 1024 : 0)
  const body = bodyLimit && method !== "GET" ? await readSettingsBody(request, bodyLimit)
    : await readRequestBody(request, options?.body)
  if (bodyLimit && body === null)
    return NextResponse.json({ message: "The request is too large. Check the file sizes and try again." },
      { status: 413, headers: { "Cache-Control": "no-store" } })

  // A read the browser gave up must also stop in the API. A change always runs to its end.
  const signal = method === "GET" || method === "HEAD" ? request.signal : undefined
  try {
    const response = await fetch(url, {
      method,
      signal,
      headers: buildForwardHeaders(
        bearerToken,
        request,
        options,
        method !== "GET" && method !== "HEAD" && body !== undefined,
      ),
      body,
      ...(body instanceof ReadableStream ? { duplex: "half" } : {}),
      ...(bodyLimit ? { redirect: "error" as const } : {}),
      cache: "no-store",
    })

    const headers = buildResponseHeaders(response)
    if (discovery || bodyLimit || /\/(reducible-seats|refresh|devices\/overview|azure\/costs)$/.test(path.split("?", 1)[0])) headers.set("Cache-Control", "no-store")
    return new NextResponse(response.status === 204 ? null : await response.arrayBuffer(), {
      status: response.status,
      headers,
    })
  } catch (error) {
    if (signal?.aborted) return new NextResponse(null, { status: 499 })
    throw error
  }
}
