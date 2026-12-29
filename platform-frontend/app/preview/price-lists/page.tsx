import BillingPreview, { type PreviewQuery } from "@/components/billing/BillingPreview"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<PreviewQuery> }) {
  return <BillingPreview area="price-lists" query={await searchParams} />
}
