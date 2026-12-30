import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import Quotations from "@/components/billing/Quotations"
import { portalAccess } from "@/lib/internal-api"
import { loadModuleAccess } from "@/lib/overview-loader"
import { customerCanView } from "@/lib/roles"
import { ADMIN_PREFIX, canOrderLicenses } from "@/lib/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Quotations" }

export default async function CustomerQuotations() {
  const { me } = await portalAccess()
  if (!me.customerId) redirect(me.roles.includes("Partner.Admin") ? ADMIN_PREFIX + "/billing?tab=quotations" : "/dashboard")
  const access = await loadModuleAccess()
  const canAnswer = canOrderLicenses({ roles: me.roles, licensesEnabled: access.licensesEnabled, commerceMode: me.customer?.licensesCommerceMode })
  return <PortalShell variant="customer" active="quotations" me={me} {...access}>
    {access.pricesEnabled && customerCanView(me.roles, "licenses")
      ? <Quotations customerId={me.customerId} name={me.customer?.name ?? ""} userId={me.userId} canAnswer={canAnswer} />
      : <div className="empty-panel">Quotations are unavailable. Ask your administrator about access to prices.</div>}
  </PortalShell>
}
