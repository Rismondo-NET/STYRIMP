import AzureReport from "@/components/billing/AzureReport"
import { BillingTabs } from "@/components/billing/AzureUsage"
import type { CostQuery } from "@/lib/azure-costs"
import ModuleAccessHint from "@/components/ModuleAccessHint"
import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import EstimateView from "@/components/billing/EstimateView"
import { safeAuth } from "@/lib/auth"
import type { Estimate } from "@/lib/billing"
import { loadMe } from "@/lib/internal-api"
import { loadModuleAccess, loadOptionalJson } from "@/lib/overview-loader"
import { hasOnlyKnownRoles } from "@/lib/roles"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"

export default async function BillingPage({ searchParams }: { searchParams: Promise<CostQuery> }) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasOnlyKnownRoles(session.user?.roles)) redirect("/role-required")
  const me = await loadMe()
  if (!me.customerId) redirect(me.roles.some(role => role.startsWith("Partner.")) ? `${ADMIN_PREFIX}/billing` : "/dashboard")
  const [access, query] = await Promise.all([loadModuleAccess(), searchParams])
  const azure = access.azureBilling && (!access.licenseBilling || query.tab === "azure")
  const estimate = !azure && access.licenseBilling
    ? await loadOptionalJson<Estimate>(`/api/v1/customers/${me.customerId}/billing/estimate`) : null
  return <PortalShell variant="customer" active="billing" me={me} licensesEnabled={access.licensesEnabled} azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled} autopilotEnabled={access.autopilotEnabled}>
    {azure ? <AzureReport admin={false} customerId={me.customerId} query={query} both={access.licenseBilling} /> :
      <section className="billing-page">
        <h1 className="page-heading">Billing</h1>
        {access.licenseBilling && access.azureBilling && <BillingTabs admin={false} />}
        {estimate?.data ? <EstimateView customerId={access.licensesEnabled ? me.customerId : undefined} estimate={estimate.data} /> :
          <div className="empty-panel">{estimate || access.moduleError ? "Billing is unavailable. Try again in a few minutes."
            : <>Billing is not enabled for your account. <ModuleAccessHint roles={me.roles} /></>}</div>}
      </section>}
  </PortalShell>
}
