import { redirect } from "next/navigation"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import type { SignInSettings } from "@/lib/access-requests"
import PartnerOverview from "@/components/PartnerOverview"
import { everyCustomer } from "@/lib/customer-selection"
import type { Setup, StoredOverview } from "@/lib/partner-overview"
import OverviewView from "@/components/OverviewView"
import PortalShell from "@/components/PortalShell"
import { safeAuth } from "@/lib/auth"
import { announcedVersion, type UpdateStatus } from "@/lib/updates"
import { loadOptionalJson, loadOverview } from "@/lib/overview-loader"
import { loadPartnerScope } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

type PageProps = { searchParams: Promise<{ customerId?: string | string[] }> }

export default async function PartnerOverviewPage({ searchParams }: PageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  const roles = session.user?.roles ?? []
  if (!roles.includes("Partner.Admin") && !roles.includes("Partner.DeviceOperator")) redirect("/dashboard")

  const { me, customers, customer, problem, unavailableId, requestedId } = await loadPartnerScope((await searchParams).customerId)
  const admin = roles.includes("Partner.Admin") && me.roles.includes("Partner.Admin")
  const setup = admin ? await loadOptionalJson<Setup>("/api/v1/admin/setup") : null
  if (admin && problem !== "failed" && (!requestedId || requestedId === everyCustomer)) {
    const alerts = await loadOptionalJson<StoredOverview>("/api/v1/admin/attention")
    return <PartnerOverview me={me} customers={customers} setup={setup?.data ?? null} data={alerts.data} />
  }
  if (!customer) {
    return <PortalShell variant="admin" active="overview" allCustomers={admin} me={me} customers={customers} unavailableId={unavailableId} title="Overview">
      <CustomerUnavailable problem={problem} canAdd={roles.includes("Partner.Admin")} />
    </PortalShell>
  }

  const licensesEnabled = customer.allowedModules.includes("licenses")
  const azureEnabled = customer.allowedModules.includes("azure")
  const [data, updates, access] = await Promise.all([
    loadOverview({ audience: "partner", customerId: customer.id, licensesEnabled, azureEnabled, viewLicenses: admin }),
    admin ? loadOptionalJson<UpdateStatus>("/api/v1/admin/updates") : null,
    admin ? loadOptionalJson<SignInSettings>("/api/v1/admin/customer-sign-in") : null,
  ])

  return <OverviewView variant="admin" setup={setup?.data} partnerCustomer={customer} updatesUnavailable={updates?.data === null} access={access?.data === null ? null : access?.data?.customers.find(c => c.id === customer.id)} updateVersion={announcedVersion(updates?.data)} me={me} customerId={customer.id} customers={customers}
    licensesEnabled={licensesEnabled} azureEnabled={azureEnabled} customerStatus={customer.status} licenseSync={customer} {...data} />
}
