export type Area = "licenses" | "devices"
export type UpdateState = "updating" | "failed" | "idle"
type Result = { outcome: string; lastSyncedAt: string | null; retryAt: string | null }

// Retain the in-flight promise across effect cleanups, including Strict Mode's first mount.
export function refreshWindow() {
  let next = 0
  let pending: Promise<Result> | undefined
  let failed = false
  return function check(area: Area, at: string | null | undefined, read: () => Promise<Result>,
    show: (state: UpdateState) => void, reload: () => void) {
    const limit = (area === "devices" ? 15 : 5) * 60_000
    const now = Date.now()
    const shown = at ? Date.parse(at) : 0
    if (shown > now - limit) {
      show("idle")
      return
    }
    if (!pending && now < next) {
      if (failed) show("failed")
      return
    }
    if (!pending) {
      next = now + limit
      pending = read().catch(() => ({ outcome: "failed", lastSyncedAt: null, retryAt: null }))
        .then(result => {
          pending = undefined
          failed = result.outcome === "failed" || result.outcome === "waiting"
          if (result.retryAt) next = Math.max(next, Date.parse(result.retryAt))
          return result
        })
    }
    show("updating")
    return pending.then(result => {
      show(failed ? "failed" : "idle")
      if (result.outcome === "synced" || (result.outcome === "current" && result.lastSyncedAt && Date.parse(result.lastSyncedAt) > shown)) reload()
    })
  }
}

export function observeInventory(check: ReturnType<typeof refreshWindow>, area: Area, at: string | null | undefined,
  read: () => Promise<Result>, show: (state: UpdateState) => void, reload: () => void) {
  if (window.location.pathname.startsWith("/preview")) return
  let active = true
  let running = false
  const run = () => {
    if (document.hidden || running) return
    const request = check(area, at, read, value => { if (active) show(value) }, () => { if (active) reload() })
    if (request) {
      running = true
      void request.finally(() => { running = false })
    }
  }
  run()
  window.addEventListener("focus", run)
  document.addEventListener("visibilitychange", run)
  return () => {
    active = false
    window.removeEventListener("focus", run)
    document.removeEventListener("visibilitychange", run)
  }
}
