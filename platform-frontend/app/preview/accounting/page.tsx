import { notFound } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import AccountingSettings from "@/components/AccountingSettings"
import { softwareCustomers } from "@/components/preview/fixtures"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ state?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { state } = await searchParams
  return <PortalShell variant="admin" active="settings" preview me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <AccountingSettings preview={state !== "live"} initial={{
      enabled: state !== "disabled", address: "https://bridge.invalid", revision: 1, allowPrivateAddress: false,
      tokenState: state === "unreadable" ? "unreadable" : state === "disabled" ? "missing" : "saved",
      customers: softwareCustomers.map((c, i) => ({ id: c.id, name: c.name, status: c.status, tenantId: c.tenantId, number: i ? "000" + i : null })),
    }} />
  </PortalShell>
}
