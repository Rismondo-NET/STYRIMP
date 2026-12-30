import { notFound } from "next/navigation"
import OverlaysPreview from "@/components/preview/OverlaysPreview"

export const dynamic = "force-dynamic"

export default function Preview() {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  return <OverlaysPreview />
}
