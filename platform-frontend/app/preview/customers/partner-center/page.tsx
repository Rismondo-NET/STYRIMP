import { notFound } from "next/navigation"
import CustomersPreview from "@/components/preview/CustomersPreview"

export const dynamic = "force-dynamic"

export default async function CustomersPreviewPage({ searchParams }: { searchParams: Promise<{ customerId?: string; state?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  return <CustomersPreview discovery {...await searchParams} />
}
