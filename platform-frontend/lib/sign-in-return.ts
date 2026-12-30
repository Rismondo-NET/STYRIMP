import { ADMIN_PREFIX, buildLinks, type NavigationInput } from "./navigation.ts"

type Side = NavigationInput["variant"]
export const staffLogin = ADMIN_PREFIX + "/login"

// Auth.js passes the address of a refused sign-in through its redirect callback. Only these exact ones survive.
const staffRefusals = new Set(["StaffMembership", "StaffGuest", "StaffAccess"].map(code => `${staffLogin}?error=${code}`))

export function isStaffRefusal(location: string | null) {
  if (!location) return false
  try {
    const { pathname, search } = new URL(location, "http://localhost")
    return staffRefusals.has(pathname + search)
  } catch {
    return false
  }
}

function destinations(variant: Side) {
  return new Set(Object.values(buildLinks({ variant, roles: [] }))
    .map(link => link.split(/[?#]/, 1)[0])
    .filter(path => path.startsWith(ADMIN_PREFIX + "/") === (variant === "admin")))
}
const pages = { admin: destinations("admin"), customer: destinations("customer") }

// Match the literal page before any URL normalisation. Never decode a path into a different route.
export function returnAddress(value: unknown, side: Side): string | undefined {
  if (typeof value !== "string" || value.length > 1024 || /[^!-~]/.test(value) || !pages[side].has(value.split("?", 1)[0])) return
  try {
    const decoded = decodeURIComponent(value)
    if (/[\\#@%:\p{Cc}]/u.test(decoded) || decoded.includes("//") ||
        /[?&;][^?&;=]*(?:token|code|secret|password|assertion|state)[^?&;=]*(?:=|&|$)/i.test(decoded)) return
    return value
  } catch {
    return
  }
}

export function loginAddress(side: Side, address: unknown) {
  const page = side === "admin" ? staffLogin : "/login"
  const target = returnAddress(address, side)
  return target && target !== "/dashboard" ? page + "?" + new URLSearchParams({ returnTo: target }) : page
}

export function completionAddress(side: Side, address: unknown) {
  const params = new URLSearchParams()
  if (side === "admin") params.set("staff", "1")
  const target = returnAddress(address, side)
  if (target) params.set("returnTo", target)
  return params.size ? "/signed-in?" + params : "/signed-in"
}

// Auth.js supplies a relative URL on submission and an absolute cookie on callback.
export function authDestination(baseUrl: string, url: string, kind: "staff" | "organisation") {
  const path = url.startsWith(baseUrl + "/") ? url.slice(baseUrl.length) : url
  if (path === "/login") return path
  if (kind === "organisation") return returnAddress(path, "customer") ?? "/dashboard"
  if (path === staffLogin || staffRefusals.has(path)) return path
  if (path.split("?", 1)[0] !== "/signed-in") return completionAddress("admin", undefined)
  const params = new URLSearchParams(path.slice("/signed-in".length))
  return completionAddress("admin", params.get("returnTo"))
}
