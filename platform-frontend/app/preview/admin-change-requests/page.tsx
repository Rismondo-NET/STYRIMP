import { notFound } from "next/navigation"
import { manualSteps } from "@/lib/change-request-steps"
import PortalShell from "@/components/PortalShell"
import ChangeRequestsPreview from "@/components/preview/ChangeRequestsPreview"
import { buildPreviewMe } from "@/components/licenses/preview-fixtures"
import { switcherPreviewCustomers } from "@/components/preview/fixtures"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ status?: string; search?: string; kind?: string; state?: string; customerId?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { state, customerId, ...initial } = await searchParams
  const customer = switcherPreviewCustomers.find(item => item.id === customerId)
  return <PortalShell variant="admin" active="changes" allCustomers preview me={buildPreviewMe("admin", "approval_required")}
    customers={switcherPreviewCustomers.slice(0, 3)} customerId={customer?.id}>
    <ChangeRequestsPreview key={`${state}:${customer?.id}`} audience="admin" guides={manualSteps} state={state ?? null} customerId={customer?.id} initial={initial} />
  </PortalShell>
}
