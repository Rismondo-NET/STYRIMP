export type FailedPeriod = {
  period: "current" | "last"; problem: string; stage: string; reason: string | null; message: string; nextAttemptAt: string | null
  /** The fields below are absent in answers of an older API. */
  category?: string; needsAction?: boolean; nextStep?: string; link?: string | null; failureCount?: number; diagnostic?: string
  failedAt?: string | null; failedVersion?: string | null
}
export type SyncPeriod = {
  period: "current" | "last"; month: string; state: "waiting" | "preparing" | "available" | "kept" | "empty" | "failed"
  startedAt: string | null; hasSnapshot: boolean
}

export type SyncStatus = {
  readAt?: string; periods?: SyncPeriod[]; waitingForInvoices?: boolean; earliestCheckAt?: string | null
  enabled: boolean; state: "off" | "never" | "waiting" | "running" | "ok" | "failed"; stale: boolean; problem: string | null; message: string | null
  lastAttemptAt: string | null; lastSuccessAt: string | null; nextAttemptAt: string | null
  failedPeriods?: FailedPeriod[]
  /** False while background jobs are off. Absent in answers of an older API. */
  backgroundJobs?: boolean
  months: { month: string; syncedAt: string; dataThrough: string; lineCount: number; unmatchedCustomers: number; keptEarlierData: boolean }[]
}

export function periodStatus(item: SyncPeriod, when: (value: string) => string) {
  switch (item.state) {
    case "preparing": return item.startedAt ? `Microsoft is preparing the export (requested ${when(item.startedAt)}).` : "Microsoft is preparing the export."
    case "available": return "Estimates available"
    case "empty": return "No usage reported"
    case "kept": return "Kept earlier estimates"
    case "failed": return "Sync failed. See the explanation below."
    default: return "Waiting for its turn"
  }
}

export function syncSummary(status: SyncStatus) {
  if (!status.enabled || status.backgroundJobs === false) return null
  if (status.waitingForInvoices) return "STYRIMP is reading Microsoft invoices first. Azure usage will continue after the invoice export."
  const current = status.periods?.find(p => p.period === "current")
  const last = status.periods?.find(p => p.period === "last")
  if (current?.state === "available" && last?.state === "preparing")
    return "Current-month estimates are available. Microsoft is still preparing the previous month."
  if (last?.state === "available" && current?.state === "preparing")
    return "Previous-month estimates are available. Microsoft is still preparing the current month."
  return null
}

export function nextCheck(status: SyncStatus, now: number, when: (value: string) => string) {
  if (!status.enabled || status.backgroundJobs === false) return "Not scheduled"
  const at = status.earliestCheckAt === undefined ? status.nextAttemptAt : status.earliestCheckAt
  if (at && Date.parse(at) > now) return when(at)
  return status.state === "running" ? "In progress" : "Due now"
}

/** Only poll the partner status while work remains. Refresh the report on each publication and once on completion. */
export function reportWatch(status?: SyncStatus | null) {
  if (!status?.enabled || status.backgroundJobs === false ||
    (!["running", "waiting", "never"].includes(status.state) && !status.periods?.some(p => p.state === "preparing"))) return null
  return JSON.stringify(status.months.map(m => [m.month, m.syncedAt, m.keptEarlierData]))
}

export const kinds: Record<string, string> = {
  access: "Access to Microsoft is missing or was refused",
  unavailable: "Microsoft is unavailable, limiting requests or did not keep the export",
  verify: "STYRIMP could not verify the export",
  local: "STYRIMP could not save the usage",
  unknown: "The cause is not known",
}

/** Empty list after a success is what Microsoft reported. It says nothing about permission or about real usage. */
export function emptyResult(status: SyncStatus): "reported-none" | "never" | null {
  if (status.months.length) return null
  return status.lastSuccessAt ? "reported-none" : "never"
}

/** Also true after a later failure, so the sentence names the last successful sync and never "the last sync". */
export const noUsageHeading = (lastSuccessAt: string, when: (value: string) => string) => `The last successful sync on ${when(lastSuccessAt)} returned no usage.`
export const storedFigures = "These are the last stored figures. A failed period leaves its stored figures unchanged. Each row shows when it was updated."

/** Stored failures stay visible while a sync is queued or running. Each names its own time and version, so none looks like the new result. */
export function progress(status: SyncStatus) {
  if (!status.enabled || !["running", "waiting"].includes(status.state)) return null
  return `${status.state === "running" ? "A sync is running." : "A sync is queued."} Until it finishes, these are the last stored failures.`
}

export function failedText(period: FailedPeriod, when: (value: string) => string) {
  if (period.failedAt === undefined) return ""
  if (!period.failedAt) return "Stored by an older version of STYRIMP, so the time is not known."
  return `Failed ${when(period.failedAt)}${period.failedVersion ? ` with version ${period.failedVersion}` : ""}.`
}

/** One sentence when the periods failed in the same minute, one per period when they differ. */
export function failedLines(group: FailedPeriod[], when: (value: string) => string) {
  const lines = group.map(p => failedText(p, when))
  return (lines.every(line => line === lines[0]) ? lines.slice(0, 1) : lines.map((line, i) => `${periodName(group[i].period)}: ${line}`)).filter(Boolean)
}

export const periodName = (period: FailedPeriod["period"]) => period === "last" ? "Previous billing period" : "Current billing period"

/** Periods that failed with the same code share one explanation. An older API names no category and stays one by one. */
export function groupFailures(periods: FailedPeriod[]) {
  const groups = new Map<string, FailedPeriod[]>()
  for (const p of periods) {
    const key = p.category ? `${p.problem}:${p.reason ?? ""}` : p.period
    groups.set(key, [...(groups.get(key) ?? []), p])
  }
  return [...groups.values()]
}

export const jobsOff = "Background jobs are off, so STYRIMP does not try again. Turn them on in Settings > General."

export function retryText(period: FailedPeriod, when: (value: string) => string, now = Date.now()) {
  const next = period.nextAttemptAt && Date.parse(period.nextAttemptAt) > now ? `Earliest retry ${when(period.nextAttemptAt)}.` : ""
  return period.category ? `STYRIMP tries again by itself. ${next}`.trim() : next
}

/** One sentence when the periods agree on the time, one per period when they differ. */
export function retryLines(group: FailedPeriod[], when: (value: string) => string, backgroundJobs = true, now = Date.now()) {
  if (!backgroundJobs) return [jobsOff]
  if (group.every(p => p.nextAttemptAt === group[0].nextAttemptAt)) return [retryText(group[0], when, now)]
  return group.map(p => `${periodName(p.period)}: ${retryText(p, when, now)}`)
}
