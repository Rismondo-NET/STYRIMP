import { notFound } from "next/navigation"
import FlytimpPreview from "@/components/preview/FlytimpPreview"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ customerId?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  return <FlytimpPreview customerId={(await searchParams).customerId} />
}
