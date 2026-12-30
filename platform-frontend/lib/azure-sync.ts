export type FailedPeriod = {
  period: "current" | "last"; problem: string; stage: string; reason: string | null; message: string; nextAttemptAt: string | null
  /** The fields below are absent in answers of an older API. */
  category?: string; needsAction?: boolean; nextStep?: string; link?: string | null; failureCount?: number; diagnostic?: string
  failedAt?: string | null; failedVersion?: string | null
}
export type SyncStatus = {
  enabled: boolean; state: "off" | "never" | "waiting" | "running" | "ok" | "failed"; stale: boolean; problem: string | null; message: string | null
  lastAttemptAt: string | null; lastSuccessAt: string | null; nextAttemptAt: string | null
  failedPeriods?: FailedPeriod[]
  /** False while background jobs are off. Absent in answers of an older API. */
  backgroundJobs?: boolean
  months: { month: string; syncedAt: string; dataThrough: string; lineCount: number; unmatchedCustomers: number; keptEarlierData: boolean }[]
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

export function retryText(period: FailedPeriod, when: (value: string) => string) {
  const next = period.nextAttemptAt ? `Next attempt ${when(period.nextAttemptAt)}.` : ""
  return period.category ? `STYRIMP tries again by itself. ${next}`.trim() : next
}

/** One sentence when the periods agree on the time, one per period when they differ. */
export function retryLines(group: FailedPeriod[], when: (value: string) => string, backgroundJobs = true) {
  if (!backgroundJobs) return [jobsOff]
  if (group.every(p => p.nextAttemptAt === group[0].nextAttemptAt)) return [retryText(group[0], when)]
  return group.map(p => `${periodName(p.period)}: ${retryText(p, when)}`)
}
