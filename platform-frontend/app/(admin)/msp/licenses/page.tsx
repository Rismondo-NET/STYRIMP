import PortalShell from "@/components/PortalShell"
import AdminLicensesPage from "@/components/AdminLicensesPage"
import { requirePageSession } from "@/lib/page-session"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import { legacyOrdersHref } from "@/lib/navigation"
import { loadOptionalJson } from "@/lib/overview-loader"
import type { LicenseSubscriptionSummaryItem } from "@/types/customers"
import { loadPartnerScope } from "@/lib/partner-scope"
import { notFound, redirect } from "next/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Licenses" }

type PageProps = {
  searchParams?: Promise<{
    customerId?: string | string[]
    requestId?: string
    preview?: string
    mode?: string
    basket?: string
    tab?: string
  }>
}

export default async function AdminLicensesRoute({ searchParams }: PageProps) {
  const resolvedSearchParams = await searchParams
  if (resolvedSearchParams?.preview === "1") {
    if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
    const query = new URLSearchParams()
    for (const key of ["mode", "basket", "tab", "requestId", "customerId"] as const) {
      const value = resolvedSearchParams[key]
      if (value !== undefined) for (const item of Array.isArray(value) ? value : [value]) query.append(key, item)
    }
    redirect(`/preview/admin-licenses?${query.toString()}`)
  }

  const orders = legacyOrdersHref("admin", resolvedSearchParams)
  if (orders) redirect(orders)

  const session = await requirePageSession("admin")

  if (!session.user?.roles?.includes("Partner.Admin")) {
    redirect("/dashboard")
  }

  const { me, customers, hasCustomers, customer, problem, unavailableId } = await loadPartnerScope(resolvedSearchParams?.customerId)
  const subscriptions = customer
    ? await loadOptionalJson<LicenseSubscriptionSummaryItem[]>(`/api/v1/admin/customers/${encodeURIComponent(customer.id)}/licenses/subscriptions`)
    : null

  return (
    <PortalShell
      variant="admin"
      active="licenses"
      me={me}
      customerId={customer?.id}
      customers={customers} hasCustomers={hasCustomers} unavailableId={unavailableId}
      title={customer ? undefined : "Licenses"}
    >
      {customer ? <AdminLicensesPage key={customer.id} me={me} customer={customer} subscriptions={subscriptions?.data ?? null} />
        : <CustomerUnavailable problem={problem} canAdd={session.user.roles.includes("Partner.Admin")} />}
    </PortalShell>
  )
}
