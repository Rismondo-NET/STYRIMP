import { NextRequest } from "next/server"
import { isAccountingSettingsPath, isCustomerModulesPath, isCustomerTagsPath, isFavouritesPath, isFlytimpPath, platformPath } from "@/lib/proxy-path"
import { proxyToPlatformApi } from "@/lib/server-api"

export const dynamic = "force-dynamic"

type RouteContext = { params: Promise<{ path: string[] }> }

async function proxy(request: NextRequest, context: RouteContext) {
  const pathname = platformPath((await context.params).path)
  if (!pathname) return Response.json({ message: "Use the original console link and try again." }, { status: 403 })
  const path = pathname + request.nextUrl.search
  if (request.method === "PUT" && path !== "/api/v1/attention/silenced" && !isCustomerModulesPath(pathname) && !isCustomerTagsPath(pathname) && !isFlytimpPath(pathname) && !isAccountingSettingsPath(pathname) && !isFavouritesPath(pathname)) return new Response(null, { status: 405 })
  return proxyToPlatformApi(request, path)
}

export const GET = proxy
export const POST = proxy
export const PUT = proxy
export const DELETE = proxy
