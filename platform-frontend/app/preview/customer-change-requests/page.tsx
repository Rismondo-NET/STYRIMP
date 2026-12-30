import { notFound } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import ChangeRequestsPreview from "@/components/preview/ChangeRequestsPreview"
import { buildPreviewMe } from "@/components/licenses/preview-fixtures"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ status?: string; search?: string; kind?: string; state?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { state, ...initial } = await searchParams
  return <PortalShell variant="customer" active="changes" preview me={buildPreviewMe("customer", "approval_required")}
    licensesEnabled azureEnabled billingEnabled autopilotEnabled changesEnabled>
    <ChangeRequestsPreview key={state} audience="customer" state={state ?? null} initial={initial} />
  </PortalShell>
}
