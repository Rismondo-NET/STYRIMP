import { notFound } from "next/navigation"
import CustomersPreview from "@/components/preview/CustomersPreview"

export const dynamic = "force-dynamic"

export default async function CustomerPreviewPage({ searchParams }: { searchParams: Promise<{ customerId?: string; state?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { customerId, state } = await searchParams
  return <CustomersPreview customerId={customerId} state={state} single />
}
