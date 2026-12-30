export type FailedPeriod = {
  period: "current" | "last"; problem: string; stage: string; reason: string | null; message: string; nextAttemptAt: string | null
  /** The fields below are absent in answers of an older API. */
  month?: string; category?: string; needsAction?: boolean; nextStep?: string; link?: string | null
  retry?: "daily" | "backoff"; failureCount?: number; diagnostic?: string
}
export type SyncStatus = {
  enabled: boolean; state: "off" | "never" | "waiting" | "running" | "ok" | "failed"; stale: boolean; problem: string | null; message: string | null
  lastAttemptAt: string | null; lastSuccessAt: string | null; nextAttemptAt: string | null
  failedPeriods?: FailedPeriod[]
  months: { month: string; syncedAt: string; dataThrough: string; lineCount: number; unmatchedCustomers: number; keptEarlierData: boolean }[]
}

export const kinds: Record<string, string> = {
  access: "Access to Microsoft is missing or was refused",
  unavailable: "Microsoft is temporarily unavailable or limiting requests",
  verify: "STYRIMP could not verify the export",
  local: "STYRIMP could not save the usage",
  unknown: "The cause is not known",
}

/** Empty list after a success is what Microsoft reported. It says nothing about permission or about real usage. */
export function emptyResult(status: SyncStatus): "reported-none" | "never" | null {
  if (status.months.length) return null
  return status.lastSuccessAt ? "reported-none" : "never"
}

/** Figures stay as stored when the newest attempt failed. Rows of an affected month say so. */
export function fromLastSuccess(status: SyncStatus, month: string) {
  if (!status.enabled || !status.problem) return false
  const failed = status.failedPeriods
  return !failed?.length || failed.some(p => p.month === month || p.month === undefined)
}

export function retryText(period: FailedPeriod, when: (value: string) => string) {
  const next = period.nextAttemptAt ? `Next attempt ${when(period.nextAttemptAt)}.` : "At the latest at the daily run, 03:00 UTC."
  return period.retry === "daily"
    ? `STYRIMP tries again by itself once a day. ${next} After you fixed it, choose Sync now to try at once.`
    : `STYRIMP tries again by itself, with pauses that grow from 5 minutes up to 4 hours. ${next}`
}
