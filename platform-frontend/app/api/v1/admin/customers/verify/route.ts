import { NextRequest } from "next/server"
import { customerAction } from "@/app/api/admin/customers/customer-action"

export async function POST(request: NextRequest) {
  return customerAction(request, "/api/v1/admin/customers/verify")
}
