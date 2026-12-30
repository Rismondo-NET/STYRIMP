import { backupMessages, type BackupStatus } from "./backups.ts"

export type BackupReport = { tone: "status" | "alert"; text: string }

const base = "/api/v1/admin/backups"

/**
 * One backup with the settings that exist, started only by the caller. It sends no schedule, so the settings stay as they are.
 * Reports what the host answered and returns true only when the host confirmed this request as saved or verified.
 */
export async function backupOnce(request: typeof fetch, signal: AbortSignal, report: (report: BackupReport) => void,
  { poll = 2500, limit = 120000 }: { poll?: number; limit?: number } = {}) {
  const read = async () => {
    const response = await request(base, { cache: "no-store", signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]) })
    if (!response.ok) throw new Error()
    return await response.json() as BackupStatus
  }
  try {
    report({ tone: "status", text: "Asking the host to back up..." })
    const status = await read()
    if (status.pending) { report({ tone: "alert", text: "A backup is already running. Open Backups to follow it." }); return false }
    if (status.lowSpace) { report({ tone: "alert", text: backupMessages.space }); return false }
    const response = await request(base, { method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ revision: status.revision, values: null }), signal: AbortSignal.any([signal, AbortSignal.timeout(15000)]) })
    const data = await response.json().catch(() => null)
    if (response.status !== 202 || !data?.requestId) { report({ tone: "alert", text: data?.message || "The host declined the request. Open Backups to see why." }); return false }
    report({ tone: "status", text: "Waiting for the host to finish the backup..." })
    const started = Date.now()
    while (!signal.aborted && Date.now() - started < limit) {
      await new Promise<void>(resolve => { const timer = setTimeout(resolve, poll); signal.addEventListener("abort", () => { clearTimeout(timer); resolve() }, { once: true }) })
      if (signal.aborted) return false
      const result = (await read().catch(() => null))?.lastResult
      if (!result || result.requestId !== data.requestId) continue
      const good = result.state === "verified" || result.state === "saved"
      report({ tone: good ? "status" : "alert", text: backupMessages[result.state] })
      return good
    }
    if (!signal.aborted) report({ tone: "alert", text: "The host did not confirm the backup. Open Backups to check the result before trying again." })
    return false
  } catch {
    if (!signal.aborted) report({ tone: "alert", text: "Could not reach the backup service on the host. Open Backups to check it." })
    return false
  }
}

/** Answers like a host that is up, for the demo and the previews. Nothing is sent anywhere. */
export function previewBackupRequest(): typeof fetch {
  let id = ""
  return async (_url, init) => {
    if (init?.method === "POST") { id = "preview"; return Response.json({ requestId: id }, { status: 202 }) }
    return Response.json({ revision: "preview", pending: false, lowSpace: false, lastResult: id ? { requestId: id, state: "verified", at: new Date().toISOString() } : null })
  }
}
