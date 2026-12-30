import { formatDate, formatDateTime, parseDate, viennaTime } from "../datetime.ts"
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

export function entraLink(id: string | null) {
  return id && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(id) && !/^0{8}(-0{4}){3}-0{12}$/.test(id)
    ? "https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationMenuBlade/~/Overview/appId/" + id : null
}

export function nextStep(item: ClientSecretStatus) {
  if (item.unreadable) return "Check the storage key or restore a credential backup."
  if (item.replacement?.confirmBy) return "Sign in as a partner administrator by " + formatDateTime(item.replacement.confirmBy) + " to keep this app."
  if (item.key === "AZURE_AD_CLIENT_SECRET" && item.replacement?.state === "prepared")
    return "Review the replacement and complete a trial sign-in."
  if (item.expired) return "Replace the expired secret."
  if (!item.configured || !entraLink(item.clientId) || !entraLink(item.tenantId))
    return item.key === "CUSTOMER_PORTAL_CLIENT_SECRET" ? "Set up only if customers use their own organisation." : "Complete the installation settings."
  if (item.expiresSoon) return "Replace the secret before it expires."
  if (!item.expiresAt) return "Record the expiry date."
  if (!item.checkedAt) return "Check the secret with Microsoft."
  return null
}

export function accessTime(item: ClientSecretStatus, time?: string | null) {
  if (!time && item.key === "AZURE_AD_CLIENT_SECRET") return "Before this version was installed"
  if (time && item.changedAt && Date.parse(time) < Date.parse(item.changedAt))
    return "Not seen since the change on " + formatDate(item.changedAt)
  return formatDateTime(time, "Not seen yet")
}
