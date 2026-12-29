import { billing } from "./billing.ts"

export type EstimateItem = { productId: string; skuId: string; termDuration: string; billingPlan: string; quantity: number }
export type Option = { name: string; item: EstimateItem; unitPrice: number }
export type Catalogue = { currency: string; options: Option[]; more: boolean }

export function previewOptions(search: string, quantity: number): Catalogue {
  const options = ["Fictional Nimbus Suite", "Fictional Finch Studio"].map((name, index) => ({
    name, unitPrice: index ? 135 : 11.25,
    item: { productId: "FICT-" + (index + 1), skuId: "1", termDuration: "P1Y", billingPlan: index ? "Annual" : "Monthly", quantity },
  })).filter(({ name, item }) => (name + " " + item.productId + ":" + item.skuId).toLowerCase().includes(search.trim().toLowerCase()))
  return { currency: "EUR", options, more: false }
}

export async function estimatePdf(customerId: string, currency: string, lines: Option[], validDays: number, note: string) {
  const response = await fetch(billing + "/customers/" + encodeURIComponent(customerId) + "/estimate-pdf", {
    method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ items: lines.map(({ item }) => item), validDays, note, currency }),
  })
  if (!response.ok || response.headers.get("content-type")?.split(";")[0] !== "application/pdf") {
    const data = await response.json().catch(() => null)
    throw new Error(data?.message || "The estimate could not be downloaded. Try again.")
  }
  return response.blob()
}
