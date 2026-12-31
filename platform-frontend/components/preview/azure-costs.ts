import type { Forecast, Usage } from "@/lib/azure-costs"
import type { SyncStatus } from "@/lib/azure-sync"

const snapshots = ["2026-12-22", "2026-11-30"].map((day, i) => ({
  month: day.slice(0, 7), dataThrough: day, syncedAt: i ? "2026-12-02T03:12:00Z" : "2026-12-23T03:08:00Z",
  lineCount: [28410, 35128][i], unmatchedCustomers: i, keptEarlierData: false,
}))

const permission = "Microsoft refused the request (HTTP 401 or 403). The usual things to check are the application permission PartnerBilling.Read.All on STYRIMP - Partner Center in App registrations and the administrator consent for it. STYRIMP does not see the reason Microsoft gave. Then choose Sync now."
type Failure = NonNullable<SyncStatus["failedPeriods"]>[number]
type Detail = Omit<Failure, "period" | "diagnostic" | "failureCount" | "nextAttemptAt">
const failures: Record<string, Detail> = {
  permission: { problem: "permission", stage: "request", reason: null, message: "Microsoft refused access to partner billing. Check the permission for STYRIMP - Partner Center.",
    category: "access", needsAction: true, nextStep: permission, link: "permission-guide" },
  signin: { problem: "signin", stage: "signin", reason: null, message: "STYRIMP - Partner Center could not sign in. Check its credentials.",
    category: "access", needsAction: true, nextStep: "STYRIMP - Partner Center could not sign in. Open Settings > App registrations and check its secret, the expiry date and the tenant and client ID. Then choose Sync now.", link: "app-registrations" },
  temporary: { problem: "temporary", stage: "connection", reason: null, message: "Microsoft billing is temporarily unavailable.",
    category: "unavailable", needsAction: false, nextStep: "Microsoft billing did not answer, answered with an error or asked STYRIMP to slow down. No action is needed. If it stays for more than a day, copy the support line below and send it to support.", link: "failure-guide" },
  verify: { problem: "invalid", stage: "manifest", reason: "manifest-format", message: "The export uses a file format that STYRIMP does not support.",
    category: "verify", needsAction: true, nextStep: "Nothing in STYRIMP's settings needs a change. The whole period is refused so that no amount is lost silently. Copy the support line below and send it to support.", link: "failure-guide" },
  storing: { problem: "storing", stage: "storing", reason: null, message: "STYRIMP could not save the usage. Check the free disk space and the database.",
    category: "local", needsAction: true, nextStep: "Check the free disk space and the database of this installation, then choose Sync now.", link: "failure-guide" },
  unknown: { problem: "invalid", stage: "unknown", reason: null, message: "The usage export could not be verified.",
    category: "unknown", needsAction: true, nextStep: "STYRIMP does not know the cause. Copy the support line below and send it to support.", link: "failure-guide" },
}

export function syncDemo(state?: string): SyncStatus {
  const syncing = state === "syncing"
  const partial = state === "partial"
  const invoice = state === "invoice-first"
  const first = state === "running" || invoice || partial || state === "never"
  const empty = first && !partial || state === "empty" || state === "nousage" || state === "nousage-failed"
  const detail = state === "invalid" || syncing ? failures.verify : state === "nousage-failed" ? failures.temporary : state ? failures[state] : undefined
  const failed = Boolean(detail) || state === "stale" || state === "nousage-failed"
  const next = state === "permission" || state === "signin" ? "2026-12-27T03:00:00Z" : "2026-12-26T07:08:00Z"
  const line = (period: "current" | "last", at: Detail): Failure => ({
    ...at, period, nextAttemptAt: next, failureCount: 3, failedAt: "2026-12-26T03:08:00Z", failedVersion: "0.4.20",
    diagnostic: `STYRIMP 0.4.20; azure-sync; period=${period}; stage=${at.stage}; code=${at.problem}${at.reason ? ":" + at.reason : ""}; attempt=2026-12-26T03:08Z; failures=3`,
  })
  return {
    waitingForInvoices: invoice,
    periods: state === "off" ? [] : snapshots.map((s, i) => {
      const preparing = partial && i === 1 || (state === "running" || syncing) && i === 0
      return { period: i ? "last" : "current", month: s.month,
        state: preparing ? "preparing" : partial ? "available" : first || syncing ? "waiting" :
          failed && (!i || ["permission", "signin", "invalid"].includes(state ?? "")) ? "failed" :
            state === "stale" ? "kept" : empty ? "empty" : "available",
        startedAt: preparing ? "2026-12-23T03:08:00Z" : null, hasSnapshot: !empty && (!partial || !i) }
    }),
    enabled: state !== "off", state: invoice ? "waiting" : syncing || partial ? "running" : failed ? "failed" : state === "off" || state === "running" ? state : state === "never" ? "never" : "ok",
    stale: failed, problem: detail ? detail.problem : state === "stale" ? "temporary" : null,
    failedPeriods: !detail ? [] : state === "invalid" ? [line("current", detail), line("last", { ...detail, stage: "rows", reason: "row-EntitlementId", message: "A usage line has a missing or unusable EntitlementId value." })]
      : [line("current", detail), ...(state === "permission" || state === "signin" ? [line("last", detail)] : [])],
    message: detail ? detail.message : state === "stale" ? "Microsoft billing is temporarily unavailable." : null,
    lastSuccessAt: first ? null : snapshots[0].syncedAt, lastAttemptAt: failed ? "2026-12-26T03:08:00Z" : snapshots[0].syncedAt,
    nextAttemptAt: state === "off" ? null : failed ? next : "2026-12-24T03:00:00Z",
    months: empty ? [] : partial ? snapshots.slice(0, 1) : snapshots.map((s, i) => ({ ...s, keptEarlierData: state === "stale" && i === 1 })),
  }
}

export function usageDemo(selectedMonth: string | null, admin: boolean, empty: boolean, stale: boolean, subscriptionId?: string, markupPercent = 10, state?: string): Usage {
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
  const start = !past && (state === "new-subscription" || state === "partial") ? 18 : 1
  const gap = !past && state === "gap"
  const series = subscriptions.map((_, index) => amounts(past).map((value, i) =>
    index === 1 && (i + 1 < start || (gap && (i === 2 || i === 6))) ? null : split(value, index)))
  const values = selected < 0 ? series[0].map((v, i) => v! + (series[1][i] ?? 0)) : series[selected]
  const sum = (items: number[]) => items.reduce((a, b) => a + b, 0)
  const amount = (cost: number) => ({ total: Math.round(cost * (100 + markupPercent)) / 100, ...(admin ? { cost } : {}) })
  function forecast(index: number): Forecast | undefined {
    if (past || empty) return undefined
    if (stale) return { through: null, monthDays: 31, total: null, reason: "stale" }
    const projected = series.map((days, i) => {
      const current = sum(days.map(d => d ?? 0))
      const sample = sum(days.slice(0, 20).map(d => d ?? 0))
      const count = i === 1 ? 21 - start : 20
      return count < 7 ? current : Math.max(current, sample * (count + 11) / count)
    })
    return { from: index === 1 && start === 18 ? "2026-12-18" : "2026-12-01", through: "2026-12-20",
      monthDays: 31, reason: null, missingDays: gap && index !== 0 ? 2 : 0, withoutProjection: start === 18 && index !== 0 ? 1 : 0,
      ...amount(index < 0 ? sum(projected) : projected[index]) }
  }
  const total = sum(values.map(v => v ?? 0))
  const previous = sum(amounts(true).slice(0, 22).map(value => split(value, selected)))
  return { month: empty ? null : month, months, stale, lastSyncedAt: snapshots[Number(past)].syncedAt, dataThrough: snapshots[Number(past)].dataThrough, currency: "EUR",
    ...amount(total), forecast: forecast(selected), previousTotal: past ? null : amount(previous).total, ...(admin ? { markupPercent } : {}),
    days: values.flatMap((value, i) => value == null ? [] : [{ name: month + "-" + String(i + 1).padStart(2, "0"), ...amount(value) }]),
    subscriptionId: subscriptions[selected]?.id,
    subscriptions: subscriptions.map((item, index) => {
      const days = series[index].map(v => v ?? 0)
      return { ...item, ...amount(sum(days)), forecast: !stale && (selected < 0 || selected === index) ? forecast(index) : undefined }
    }),
    services: !past && selected === 1 && (gap || start > 1) ? [{ name: "Storage", ...amount(total) }] :
      ["Virtual Machines", "Storage", "Azure SQL Database", "Bandwidth"].map((name, i) =>
      ({ name, ...amount([total - 144, 72, 48, 24][i]) })),
  }
}
