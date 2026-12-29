import { redirect } from "next/navigation"
import { ADMIN_PREFIX } from "@/lib/navigation"

export default async function ConsolePage({ searchParams }: { searchParams: Promise<{ customerId?: string }> }) {
  const { customerId } = await searchParams
  redirect(`${ADMIN_PREFIX}/overview${typeof customerId === "string" ? `?customerId=${encodeURIComponent(customerId)}` : ""}`)
}
