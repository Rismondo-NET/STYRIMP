import { notFound } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import Quotations from "@/components/billing/Quotations"
import { sampleQuotations } from "@/components/preview/quotations"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ role?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const viewer = (await searchParams).role === "viewer"
  const me = { displayName: "Robin Example", customer: { name: "Contoso Manufacturing" }, roles: [viewer ? "Customer.Viewer" : "Customer.LicenseManager"] }
  return <PortalShell preview variant="customer" active="quotations" me={me} pricesEnabled licensesEnabled azureEnabled>
    <Quotations customerId="demo" name={me.customer.name} preview={sampleQuotations(false)} canAnswer={!viewer} />
  </PortalShell>
}
