import { legacyOrdersHref } from "@/lib/navigation"
import { notFound, redirect } from "next/navigation"
import ConsolePreview from "@/components/preview/ConsolePreview"

export const dynamic = "force-dynamic"

const pages = ["dashboard", "admin-overview", "customers", "admin-devices", "customer-devices", "admin-licenses", "customer-licenses", "admin-orders", "customer-orders", "admin-azure", "customer-azure", "client-secrets", "login", "role-required"]

export default async function PreviewPage({ params, searchParams }: {
  params: Promise<{ page: string }>
  searchParams: Promise<{ mode?: string; basket?: string; tab?: string; customerId?: string | string[]; requestId?: string }>
}) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { page } = await params
  if (!pages.includes(page)) notFound()
  const query = await searchParams
  if (page.endsWith("-licenses")) {
    const orders = legacyOrdersHref(page === "admin-licenses" ? "admin" : "customer", query, true)
    if (orders) redirect(orders)
  }
  const { mode, basket } = query
  return <ConsolePreview page={page} mode={mode} mixedBasket={basket === "mixed"} />
}
