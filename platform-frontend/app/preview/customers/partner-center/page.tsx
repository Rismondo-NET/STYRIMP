import { notFound, redirect } from "next/navigation"
import CustomersPreview from "@/components/preview/CustomersPreview"
import { partnerCenterPageOpen } from "@/lib/partner-center-page"

export const dynamic = "force-dynamic"

export default async function CustomersPreviewPage({ searchParams }: { searchParams: Promise<{ customerId?: string; state?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  if (!partnerCenterPageOpen) redirect("/preview/customers")
  return <CustomersPreview discovery {...await searchParams} />
}
