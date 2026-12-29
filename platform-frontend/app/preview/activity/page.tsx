import { notFound } from "next/navigation"
import ActivityPreview from "@/components/preview/ActivityPreview"

export const dynamic = "force-dynamic"

export default function ActivityPreviewRoute() {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  return <ActivityPreview />
}
