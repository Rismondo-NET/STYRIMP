import { createHash } from "node:crypto"
import type { JWT } from "next-auth/jwt"

type Renewal = { accessToken: string; refreshToken: string; accessTokenExpiresAt: number }
type Result = Renewal | "invalid_client" | "rejected" | "outage" | "mismatch"
type Entry = { until: number; result: Promise<Result> }

// Next can bundle the page and its loopback routes separately in the same process.
const runtime = globalThis as typeof globalThis & { customerRenewals?: Map<string, Entry> }
const entries = runtime.customerRenewals ??= new Map<string, Entry>()
export const refreshLimit = 256

export function identity(access: string) {
  const { tid, oid } = JSON.parse(Buffer.from(access.split(".")[1], "base64url").toString())
  if (typeof tid !== "string" || !tid || typeof oid !== "string" || !oid) throw new Error("Missing customer identity.")
  return { tid, oid }
}

function key(client: string, token: JWT) {
  const { tid, oid } = identity(String(token.accessToken))
  return createHash("sha256").update(JSON.stringify([client, tid, oid, token.refreshToken])).digest("hex")
}

export function forgetRefresh(client: string, token: JWT) {
  if (token.refreshToken) entries.delete(key(client, token))
}

export async function refreshCustomer(client: string, token: JWT, renew: () => Promise<Result>) {
  const now = Date.now()
  if (!token.refreshToken) return now < Number(token.accessTokenExpiresAt) ? token : null
  if (now < Number(token.accessTokenExpiresAt) - 60000) return token
  const id = key(client, token)
  let entry = entries.get(id)
  if (!entry || entry.until <= now) {
    for (const [name, old] of entries) if (old.until <= now) entries.delete(name)
    if (entries.size >= refreshLimit) entries.delete(entries.keys().next().value!)
    const pending: Entry = { until: Infinity, result: renew() }
    entries.set(id, pending)
    pending.result = pending.result.then(result => {
      if (result === "rejected") pending.until = Date.now() + 180000
      else if (result === "invalid_client") pending.until = Number(token.accessTokenExpiresAt)
      else if (typeof result === "object") pending.until = result.accessTokenExpiresAt - 60000
      else if (entries.get(id) === pending) entries.delete(id)
      return result
    })
    entry = pending
  }
  const result = await entry.result
  if (result === "invalid_client") return Date.now() < Number(token.accessTokenExpiresAt) ? token : null
  if (result === "outage") return { ...token, error: "RefreshAccessTokenError" }
  if (typeof result === "string") return null
  return { ...token, ...result, error: undefined }
}
