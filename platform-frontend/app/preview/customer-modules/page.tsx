import { notFound } from "next/navigation"
import PortalModules from "@/components/PortalModules"
import { buildPreviewMe } from "@/components/licenses/preview-fixtures"
import { moduleKeys } from "@/lib/customers"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ state?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { state } = await searchParams
  const options = moduleKeys.map(key => ({ key, enabled: state !== "off" && key !== "prices" }))
  return <PortalModules preview me={{ ...buildPreviewMe("customer", "approval_required"), mayRequestChanges: state === "granted" }}
    fallback={{ licensesEnabled: true, azureEnabled: true, billingEnabled: true, autopilotEnabled: true }}
    initial={state === "error" ? null : state === "empty" ? [] : options} />
}
