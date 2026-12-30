export type Release = { version: string; releaseId: number; notes: string; notesTruncated?: boolean | null }
export type UpdateAction = "check" | "prepare" | "install" | "cancel" | "source" | "schedule"
export type UpdateStatus = {
  state: keyof typeof labels
  installedVersion: string | null
  fromVersion?: string | null
  installedRelease?: Release | null
  progress?: { done: number; total: number } | null
  cause?: string | null
  repository?: string | null
  connected?: boolean
  tokenStored?: boolean | null
  release?: Release | null
  automaticChecks?: boolean | null
  nextCheck?: string | null
  lastCheck?: string | null
  message?: string | null
  retryAt?: string | null
  requestId?: string | null
  step?: string | null
  lastResult?: {
    id: string; version?: string | null; action: UpdateAction; state: keyof typeof labels
    message?: string | null; rolledBack: boolean; at: string
  } | null
}

export const labels = {
  unavailable: "Console updates unavailable", unconfigured: "Connect GitHub",
  ready: "Ready to check", checking: "Checking for updates", current: "Up to date",
  available: "Update available", preparing: "Downloading and checking", prepared: "Ready to install",
  installing: "Installation in progress", complete: "Update complete", failed: "Update failed", recovery: "Recovery required",
}

export const stages = ["Check", "Download and check", "Build", "Back up", "Install", "Restart and verify"]

export function stage(status: UpdateStatus) {
  switch (status.state) {
    case "checking": return 0
    case "available": case "preparing": return 1
    case "prepared": return 2
    case "failed":
      if (status.lastResult?.action === "check") return 0
      if (status.lastResult?.action === "prepare") return 1
      return installationStage(status.cause)
    case "recovery": return installationStage(status.step || (status.cause === "forward" ? "start" : null))
    case "installing": return Math.max(2, installationStage(status.step))
    case "complete": return stages.length
    default: return -1
  }
}

function installationStage(step?: string | null) {
  switch (step) {
    case "build": case "drain": return 2
    case "stop": case "backup": case "restart": return 3
    case "migrate": case "trial": case "ready": return 4
    case "commit": case "start": case "refresh": return 5
    case "restore": return 4
    case "complete": return 5
    default: return -1
  }
}

export function measuredDownload(status: UpdateStatus) {
  const bytes = status.progress
  if (status.state !== "preparing" || !bytes || !Number.isSafeInteger(bytes.done)
    || !Number.isSafeInteger(bytes.total) || bytes.total <= 0 || bytes.done < 0 || bytes.done > bytes.total) return
  return { ...bytes, percent: Math.floor(100 * bytes.done / bytes.total) }
}

// Only enough data to draw a read-only last step if the server render lost contact.
export function installationSnapshot(status: UpdateStatus, confirmedAt?: number) {
  const from = status.fromVersion || status.installedVersion
  const to = status.release?.version
  if (status.state !== "installing" || !from || !to) return
  return JSON.stringify({ from, to, step: status.step, confirmedAt })
}

export function restoreInstallation(value: string | null): (UpdateStatus & { confirmedAt?: number }) | null {
  if (!value || value.length > 256) return null
  try {
    const { from, to, step, confirmedAt } = JSON.parse(value)
    const version = /^\d{1,9}\.\d{1,9}\.\d{1,9}(-dev\.[a-f0-9]{7,40})?$/
    if (typeof from !== "string" || typeof to !== "string" || !version.test(from) || !version.test(to)
      || (step != null && (typeof step !== "string" || installationStage(step) < 0))) return null
    return { state: "installing", installedVersion: from, step, confirmedAt: Number.isSafeInteger(confirmedAt) && confirmedAt > 0 ? confirmedAt : undefined, release: { version: to, releaseId: 0, notes: "" } }
  } catch { return null }
}

export function startingVersion(status: UpdateStatus) {
  const from = status.fromVersion || status.installedVersion
  return from === status.release?.version ? null : from
}

export function connectionAge(milliseconds: number, updating: boolean) {
  const minutes = Math.floor(milliseconds / 60000)
  const age = minutes < 1 ? "less than a minute" : minutes === 1 ? "1 minute" : `${minutes} minutes`
  return `Last confirmed ${age} ago.` + (minutes >= 5
    ? ` Ask the host administrator to check ${updating ? "styrimp-updater.service and " : ""}the running containers.` : "")
}

export function updateActions(status: UpdateStatus, now: number): UpdateAction[] {
  if (status.state === "prepared" && status.release) return ["install", "cancel"]
  if (!["ready", "current", "complete", "available", "failed"].includes(status.state)
      || (status.retryAt && Date.parse(status.retryAt) > now)) return []
  return status.release ? ["check", "prepare"] : ["check"]
}

/** The version to announce. A check, download or installation that is under way needs no reminder. */
export function announcedVersion(status?: UpdateStatus | null) {
  return status && ["available", "prepared", "failed"].includes(status.state) ? status.release?.version : undefined
}

export function updateBody(action: UpdateAction, release?: Release | null) {
  return action === "check" ? {} : { version: release?.version, releaseId: release?.releaseId }
}

export const defaultRepository = "Rismondo-NET/STYRIMP"

/** The host checks the token with GitHub. This only catches typing and pasting mistakes. */
export function tokenError(token: string) {
  return /^[a-z\d_]{1,512}$/i.test(token) ? "" : "Paste the complete GitHub token."
}

const actionLabels = { check: "Update check", prepare: "Download and check", install: "Installation",
  cancel: "Cancellation", schedule: "Changing the update schedule", source: "Changing GitHub access" }

export function resultText({ action, version, state, message }: NonNullable<UpdateStatus["lastResult"]>) {
  if (action === "source" && !message) return state === "unconfigured" || state === "ready" ? "GitHub token removed." : "GitHub token saved."
  return `${actionLabels[action]}${version ? ` of ${version}` : ""} ${message ? "failed" : "completed"}.`
}

export function updateBusy(state: UpdateStatus["state"]) {
  return ["checking", "preparing", "installing"].includes(state)
}
