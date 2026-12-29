import ModuleAccessHint from "@/components/ModuleAccessHint"
import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import EstimateView from "@/components/billing/EstimateView"
import { safeAuth } from "@/lib/auth"
import type { Estimate } from "@/lib/billing"
import { fetchInternalJson, InternalApiError, loadMe } from "@/lib/internal-api"
import { loadModuleAccess } from "@/lib/overview-loader"
import { hasOnlyKnownRoles } from "@/lib/roles"

export const dynamic = "force-dynamic"

export default async function BillingPage() {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasOnlyKnownRoles(session.user?.roles)) redirect("/role-required")
  const me = await loadMe()
  if (!me.customerId) redirect(me.roles.some(role => role.startsWith("Partner.")) ? "/admin/billing" : "/dashboard")
  const [access, result] = await Promise.all([
    loadModuleAccess(),
    fetchInternalJson<Estimate>(`/api/v1/customers/${me.customerId}/billing/estimate`)
      .then(estimate => ({ estimate, refusal: null }))
      .catch(error => ({ estimate: null, refusal: error instanceof InternalApiError && error.status === 403 ? error.message : null })),
  ])
  return <PortalShell variant="customer" active="billing" me={me} licensesEnabled={access.licensesEnabled} azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled} autopilotEnabled={access.autopilotEnabled}>
    <section className="billing-page">
      <h1 className="page-heading">Billing</h1>
      {result.estimate ? <EstimateView customerId={access.licensesEnabled ? me.customerId : undefined} estimate={result.estimate} /> : <div className="empty-panel">{result.refusal
        ? <>{result.refusal} <ModuleAccessHint roles={me.roles} /></>
        : "Your estimate is unavailable. Try again in a few minutes."}</div>}
    </section>
  </PortalShell>
}
