export type Release = { version: string; releaseId: number; notes: string }
export type UpdateAction = "check" | "prepare" | "install" | "cancel" | "source" | "schedule"
export type UpdateStatus = {
  state: keyof typeof labels
  installedVersion: string | null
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
    case "installing":
      switch (status.step) {
        case "stop": case "backup": return 3
        case "migrate": case "trial": case "ready": return 4
        case "commit": case "start": case "refresh": return 5
        default: return 2
      }
    case "complete": return stages.length
    default: return -1
  }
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
