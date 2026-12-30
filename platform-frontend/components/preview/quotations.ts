import { previewOptions } from "@/lib/estimate-pdf"
import type { Quotation } from "@/lib/quotations"

export function sampleQuotations(staff: boolean): Quotation[] {
  const statuses: Quotation["status"][] = ["draft", "sent", "accepted", "declined", "withdrawn", "superseded", "sent", "accepted"]
  return statuses.map((status, index): Quotation => {
    const number = 128 - index
    const createdAt = "2026-12-20T10:00:00Z"
    return {
      id: String(number), number, label: "Q-000" + number + " v1", version: 1, currency: "EUR", status,
      createdAt, sentAt: index ? createdAt : null, updatedAt: createdAt, answeredAt: null, convertedAt: index === 7 ? createdAt : null,
      expired: index === 6, replaced: false, validUntil: index === 6 ? "2026-12-23" : "2027-01-03",
      priceListMonth: "2026-12-01", note: "For the new office.", answerNote: null,
      items: previewOptions("", 3).options.map(({ name, item, unitPrice }) => ({
        name, item, unitPrice: unitPrice.toFixed(2), total: (unitPrice * 3).toFixed(2), requestId: null,
      })),
      totals: [{ billingCycle: "MONTHLY", amount: "33.75" }, { billingCycle: "ANNUAL", amount: "405.00" }],
    }
  }).filter(q => staff || q.status !== "draft")
}
