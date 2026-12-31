import { hasPartnerAdminRole, isSameOriginMutation } from "./client-secrets/access.mjs"

// Inspect the final destination, including requests through the generic v1 proxy.
export function settingsLimit(url: string) {
  let path = new URL(url).pathname
  try { path = decodeURIComponent(path) } catch { return 0 }
  if (/^\/api\/v1\/admin\/client-secrets\/[^/]+\/app\/prepare\/?$/i.test(path)) return 32768
  if (/^\/api\/v1\/admin\/client-secrets\/[^/]+\/app\//i.test(path)) return 4096
  if (/^\/api\/v1\/admin\/access-recovery(?:\/|$)/i.test(path)) return 1_450_000
  if (/^\/api\/v1\/admin\/(?:customer-sign-in(?:\/|$)|customers\/[^/]+\/identities(?:\/|$))/i.test(path)) return 4096
  if (/^\/api\/v1\/admin\/(?:connection-status|general|backups|updates\/schedule|certificate\/internal|client-secrets\/[^/]+\/(?:installation|expiry|check))\/?$/i.test(path)) return 4096
  if (/^\/api\/v1\/admin\/certificate(?:\/(?:preview|deployments))?\/?$/i.test(path)) return 1_450_000
  return 0
}

export function canProxySettings(request: Pick<Request, "headers" | "url">, method: string, roles?: string[]) {
  return hasPartnerAdminRole(roles) && (method === "GET" || (method === "POST" && isSameOriginMutation(request)))
}

export async function readSettingsBody(request: Request, limit: number) {
  if (Number(request.headers.get("content-length")) > limit) return null
  const reader = request.body?.getReader()
  if (!reader) return Buffer.alloc(0)
  const chunks: Uint8Array[] = []
  let length = 0
  for (;;) {
    const { done, value } = await reader.read()
    if (done) return Buffer.concat(chunks)
    length += value.byteLength
    if (length > limit) {
      await reader.cancel()
      return null
    }
    chunks.push(value)
  }
}
