import { hasPartnerAdminRole, isSameOriginMutation } from "./client-secrets/access.mjs"

// Match the final API URL here so the catch-all and any other proxy route apply the same check.
export function isNotificationPath(url: string) {
  const path = new URL(url).pathname
  try {
    return /^\/api\/v1\/admin\/(?:notifications|webhooks)(?:\/|$)/i.test(decodeURIComponent(path))
  } catch {
    return /^\/api\/v1\/admin\/(?:notifications|webhooks)/i.test(path)
  }
}

export function canProxyNotifications(request: Pick<Request, "headers" | "url">, method: string, roles?: string[]) {
  return hasPartnerAdminRole(roles) && (method === "GET" || (method === "POST" && isSameOriginMutation(request)))
}

export function notificationLimit(url: string) {
  if (!isNotificationPath(url)) return 0
  try {
    if (/^\/api\/v1\/admin\/notifications\/(branding|preview)\/?$/i.test(decodeURIComponent(new URL(url).pathname))) return 384 * 1024
  } catch { /* malformed paths keep the smaller limit */ }
  return 32 * 1024
}

export function isSilencedPath(url: string) {
  const path = new URL(url).pathname
  try { return /^\/api\/v1\/attention\/silenced\/?$/i.test(decodeURIComponent(path)) }
  catch { return false }
}

export function canProxySilenced(request: Pick<Request, "headers" | "url">, method: string) {
  return method === "GET" || ((method === "PUT" || method === "DELETE") && isSameOriginMutation(request))
}
