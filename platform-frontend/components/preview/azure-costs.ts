import type { Usage } from "@/lib/azure-costs"
import type { SyncStatus } from "@/components/billing/AzureUsage"

const snapshots = ["2026-12-22", "2026-11-30"].map((day, i) => ({
  month: day.slice(0, 7), dataThrough: day, syncedAt: i ? "2026-12-02T03:12:00Z" : "2026-12-23T03:08:00Z",
  lineCount: [28410, 35128][i], unmatchedCustomers: i, keptEarlierData: false,
}))

export function syncDemo(state?: string): SyncStatus {
  const failed = state === "permission" || state === "stale" || state === "invalid"
  return {
    enabled: state !== "off", state: failed ? "failed" : state === "off" || state === "running" ? state : "ok",
    stale: failed, problem: failed ? state : null,
    failedPeriods: state === "invalid" ? [
      { period: "current", problem: "invalid", stage: "manifest", reason: "manifest-format", message: "The export uses a file format that STYRIMP does not support.", nextAttemptAt: "2026-12-26T07:08:00Z" },
      { period: "last", problem: "invalid", stage: "rows", reason: "row-EntitlementId", message: "A usage line has a missing or unusable EntitlementId value.", nextAttemptAt: "2026-12-26T07:08:00Z" },
    ] : [],
    message: failed ? state === "permission" ? "Microsoft refused access to partner billing." : "Microsoft billing is temporarily unavailable." : null,
    lastSuccessAt: snapshots[0].syncedAt, lastAttemptAt: failed ? "2026-12-26T03:08:00Z" : snapshots[0].syncedAt,
    nextAttemptAt: state === "off" ? null : failed ? "2026-12-27T03:00:00Z" : "2026-12-24T03:00:00Z",
    months: state === "empty" ? [] : snapshots.map((s, i) => ({ ...s, keptEarlierData: state === "stale" && i === 1 })),
  }
}

export function usageDemo(selectedMonth: string | null, admin: boolean, empty: boolean, stale: boolean, subscriptionId?: string, markupPercent = 10): Usage {
  const months = ["2026-12", "2026-11"]
  const past = selectedMonth === months[1]
  const month = months[Number(past)]
  const amounts = (previous: boolean) => Array.from({ length: previous ? 30 : 22 }, (_, i) =>
    (previous ? 30 : 42) + (i * 14 % 20) + (i % 7 >= 5 ? -22 : 0))
  const subscriptions = ["Contoso Production", "Contoso Development"].map((name, i) => ({
    name, id: "00000000-0000-0000-0000-00000000000" + (i + 1),
  }))
  const selected = subscriptions.findIndex(item => item.id === subscriptionId)
  const split = (value: number, index: number) => index < 0 ? value : index ? 8 : value - 8
  const values = amounts(past).map(value => split(value, selected))
  const sum = (items: number[]) => items.reduce((a, b) => a + b, 0)
  const amount = (cost: number) => ({ total: Math.round(cost * (100 + markupPercent)) / 100, ...(admin ? { cost } : {}) })
  const total = sum(values)
  const previous = sum(amounts(true).slice(0, 22).map(value => split(value, selected)))
  return { month: empty ? null : month, months, stale, lastSyncedAt: snapshots[Number(past)].syncedAt, dataThrough: snapshots[Number(past)].dataThrough, currency: "EUR",
    ...amount(total), previousTotal: past ? null : amount(previous).total, ...(admin ? { markupPercent } : {}),
    days: values.map((value, i) => ({ name: month + "-" + String(i + 1).padStart(2, "0"), ...amount(value) })),
    subscriptionId: subscriptions[selected]?.id,
    subscriptions: subscriptions.map((item, index) => ({ ...item, ...amount(sum(amounts(past).map(value => split(value, index)))) })),
    services: ["Virtual Machines", "Storage", "Azure SQL Database", "Bandwidth"].map((name, i) =>
      ({ name, ...amount([total - 144, 72, 48, 24][i]) })),
  }
}
