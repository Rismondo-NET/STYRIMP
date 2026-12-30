import AccountingInvoices from "@/components/billing/AccountingInvoices"
import AzureReport from "@/components/billing/AzureReport"
import { BillingTabs } from "@/components/billing/AzureUsage"
import type { CostQuery } from "@/lib/azure-costs"
import ModuleAccessHint from "@/components/ModuleAccessHint"
import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import EstimateView from "@/components/billing/EstimateView"
import type { Estimate } from "@/lib/billing"
import { customerCanView, outsideRole } from "@/lib/roles"
import { portalAccess } from "@/lib/internal-api"
import { loadModuleAccess, loadOptionalJson } from "@/lib/overview-loader"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Billing" }

export default async function BillingPage({ searchParams }: { searchParams: Promise<CostQuery> }) {
  const { me } = await portalAccess()
  if (!me.customerId) redirect(me.roles.some(role => role.startsWith("Partner.")) ? `${ADMIN_PREFIX}/billing` : "/dashboard")
  const [access, query] = await Promise.all([loadModuleAccess(), searchParams])
  const allowed = customerCanView(me.roles, "billing")
  const invoices = allowed && access.invoices && (query.tab === "customer-invoices" || !access.licenseBilling && !access.azureBilling)
  const tabs = { licenseBilling: access.licenseBilling, azureBilling: access.azureBilling, invoices: access.invoices }
  const azure = allowed && !invoices && access.azureBilling && (!access.licenseBilling || query.tab === "azure")
  const estimate = allowed && !invoices && !azure && access.licenseBilling
    ? await loadOptionalJson<Estimate>(`/api/v1/customers/${me.customerId}/billing/estimate`) : null
  return <PortalShell variant="customer" active="billing" me={me} licensesEnabled={access.licensesEnabled} azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled} pricesEnabled={access.pricesEnabled} changesEnabled={access.changesEnabled} autopilotEnabled={access.autopilotEnabled}>
    {invoices ? <AccountingInvoices key={me.customerId} customerId={me.customerId} access={tabs} /> :
      azure ? <AzureReport admin={false} customerId={me.customerId} query={query} access={tabs} /> :
      <section className="billing-page">
        <h1 className="page-heading">Billing</h1>
        {allowed && access.licenseBilling && (access.azureBilling || access.invoices) && <BillingTabs admin={false} access={tabs} />}
        {estimate?.data ? <EstimateView customerId={access.licensesEnabled ? me.customerId : undefined} estimate={estimate.data} /> :
          <div className="empty-panel">{!allowed ? outsideRole : estimate || access.moduleError ? "Billing is unavailable. Try again in a few minutes."
            : <>Billing is not enabled for your account. <ModuleAccessHint roles={me.roles} /></>}</div>}
      </section>}
  </PortalShell>
}
