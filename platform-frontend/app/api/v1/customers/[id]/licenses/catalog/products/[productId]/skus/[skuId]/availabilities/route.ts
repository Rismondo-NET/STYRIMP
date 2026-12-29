import { proxyToPlatformApi } from "@/lib/server-api"
import { apiPath } from "@/lib/proxy-path"
import { NextRequest } from "next/server"

type RouteContext = {
  params: Promise<{
    id: string
    productId: string
    skuId: string
  }>
}

export async function GET(request: NextRequest, context: RouteContext) {
  const { id, productId, skuId } = await context.params
  return proxyToPlatformApi(request, apiPath`/api/v1/customers/${id}/licenses/catalog/products/${productId}/skus/${skuId}/availabilities` + request.nextUrl.search)
}
