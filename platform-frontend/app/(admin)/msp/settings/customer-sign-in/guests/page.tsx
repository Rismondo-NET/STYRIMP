import { redirect } from "next/navigation"
import type { PartnerPageProps } from "@/lib/partner-scope"
import { buildLinks } from "@/lib/navigation"

export default async function Page({ searchParams }: PartnerPageProps) {
  const { customerId } = await searchParams
  redirect(buildLinks({ variant: "admin", roles: [], customerId: typeof customerId === "string" ? customerId : undefined }).guests)
}
