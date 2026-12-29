import { parseDate, viennaTime } from "../datetime.ts"
import type { ClientSecretStatus } from "../../types/client-secrets"

export function secretProblem(credential: ClientSecretStatus) {
  return credential.unreadable ? "cannot be read" : credential.expired ? "has expired" : credential.expiresSoon ? "expires within 30 days" : null
}

export function looksLikeSecretId(value: string) {
  const trimmed = value.trim().replace(/^\{(.+)\}$/, "$1")
  return /^(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i.test(trimmed)
}

export function expiryStatus(credential: ClientSecretStatus, now = Date.now()): { label: string; tone: "neutral" | "pending" | "destructive" | "success" } {
  const expiry = credential.expiresAt ? Date.parse(credential.expiresAt) : NaN
  if (!Number.isFinite(expiry)) return { label: "No expiry recorded", tone: "neutral" }
  if (credential.expired || expiry <= now) return { label: "Expired", tone: "destructive" }
  const days = Math.ceil((expiry - now) / 86_400_000)
  return { label: `Expires in ${days} ${days === 1 ? "day" : "days"}`, tone: credential.expiresSoon || days <= 30 ? "pending" : "success" }
}

export function customerAppProblem(clientId: string, value: string, expiresAt: string | null) {
  if (!/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(clientId) || /^0{8}(-0{4}){3}-0{12}$/.test(clientId))
    return "Enter the client (application) ID from Entra, including the hyphens."
  if (!value || looksLikeSecretId(value)) return "Paste the secret value from Entra. The Secret ID will not work."
  if (!expiresAt) return "Enter the expiry date as DD.MM.YYYY."
  if (Date.parse(expiresAt) <= Date.now()) return "Enter a future expiry date as DD.MM.YYYY."
  return null
}

export function secretExpiry(text: string) {
  const day = parseDate(text)
  return day ? new Date(Date.parse(viennaTime(day, "00:00", 1)) - 1).toISOString() : null
}
