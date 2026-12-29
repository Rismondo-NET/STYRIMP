import type { Usage } from "@/lib/azure-costs"
import type { UsageFile } from "@/components/billing/AzureUsage"

export const usageFiles: UsageFile[] = ["2026-12-22", "2026-12-15", "2026-11-30"].map((day, i) => ({
  id: String(i), month: day.slice(0, 7), billed: i === 2, dataThrough: day, active: i !== 1,
  fileName: `Contoso-usage-${day}.csv`, uploadedAt: day + "T18:24:00Z", uploadedBy: "Robin Admin",
  rowCount: [28410, 17823, 35128][i], unmatchedCustomers: i === 1 ? 2 : 0,
}))

export function usageDemo(selected: string | null, admin: boolean, empty: boolean): Usage {
  const months = ["2026-12", "2026-11"]
  const billed = selected === months[1]
  const month = months[Number(billed)]
  const amounts = (previous: boolean) => Array.from({ length: previous ? 30 : 22 }, (_, i) =>
    (previous ? 30 : 42) + (i * 14 % 20) + (i % 7 >= 5 ? -22 : 0))
  const values = amounts(billed)
  const sum = (items: number[]) => items.reduce((a, b) => a + b, 0)
  const amount = (cost: number) => ({ total: Math.round(cost * 112.5) / 100, ...(admin ? { cost } : {}) })
  const total = sum(values)
  const previous = sum(amounts(true).slice(0, 22))
  return { month: empty ? null : month, months, billed, dataThrough: usageFiles[billed ? 2 : 0].dataThrough, currency: "EUR",
    ...amount(total), previousTotal: billed ? null : amount(previous).total, ...(admin ? { markupPercent: 12.5 } : {}),
    days: values.map((value, i) => ({ name: month + "-" + String(i + 1).padStart(2, "0"), ...amount(value) })),
    subscriptions: ["Contoso Production", "Contoso Development"].map((name, i) => ({
      name, id: "00000000-0000-0000-0000-00000000000" + (i + 1), ...amount(i ? 240 : total - 240),
    })),
    services: ["Virtual Machines", "Storage", "Azure SQL Database", "Bandwidth"].map((name, i) =>
      ({ name, ...amount([total - 440, 216, 152, 72][i]) })),
  }
}
