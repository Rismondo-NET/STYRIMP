export function hasPartnerAdminRole(roles) {
  return Array.isArray(roles) && roles.includes("Partner.Admin")
}

// Forwarded values match the auth route and come from the reverse proxy.
export function isSameOriginMutation(request) {
  const origin = request.headers.get("origin")
  if (!origin || request.headers.get("sec-fetch-site") === "cross-site") return false
  const host = (request.headers.get("x-forwarded-host") ?? request.headers.get("host"))?.split(",")[0].trim()
  const protocol = request.headers.get("x-forwarded-proto")?.split(",")[0].trim() ?? new URL(request.url).protocol.replace(":", "")
  if (!host || !["http", "https"].includes(protocol)) return false
  try {
    return new URL(origin).origin === `${protocol}://${host}` && origin === new URL(origin).origin
  } catch {
    return false
  }
}
