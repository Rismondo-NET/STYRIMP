import { apiPath } from "@/lib/proxy-path"
import { NextRequest } from "next/server"
import { customerAction } from "@/app/api/admin/customers/customer-action"

export async function POST(request: NextRequest, context: { params: Promise<{ id: string }> }) {
  const { id } = await context.params
  return customerAction(request, apiPath`/api/v1/admin/customers/${id}/reactivate`)
}
