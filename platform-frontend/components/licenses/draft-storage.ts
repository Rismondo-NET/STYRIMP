import type { LicenseBasketDraft } from "./LicenseWorkbench"
import { withoutSeatFields } from "../../lib/assigned-seats.ts"

export function draftKeys(audience: "admin" | "customer", tenantId: string, userId: string) {
  const legacy = `licenses-basket:${audience}:${tenantId}`
  return { legacy, owned: userId && tenantId ? `${legacy}:${userId}` : null }
}

/** Carts saved without an owner are never read. */
export function dropLegacyDrafts(storage: Storage, keys: ReturnType<typeof draftKeys>) {
  storage.removeItem(keys.legacy)
}

export function readDrafts(storage: Storage, keys: ReturnType<typeof draftKeys>): LicenseBasketDraft[] {
  const saved = keys.owned && storage.getItem(keys.owned)
  if (!saved) return []
  const rows = JSON.parse(saved)
  if (!Array.isArray(rows)) return []
  const drafts = rows.filter(row => typeof row?.id === "string" && typeof row.actionType === "string"
    && typeof row.targetSkuId === "string" && row.actionType !== "azure_billing_scope_request")
  // A cart stored with seat readings is cleaned at once.
  if (drafts.some(row => Object.keys(row).some(key => key.startsWith("assignedSeats")))) {
    try { saveDrafts(storage, keys.owned!, drafts) } catch { /* Full or read-only storage must not lose the cart. */ }
  }
  return drafts.map(row => withoutSeatFields(row))
}

export function saveDrafts(storage: Storage, key: string, drafts: LicenseBasketDraft[]) {
  if (drafts.length) storage.setItem(key, JSON.stringify(drafts.map(row => withoutSeatFields(row))))
  else storage.removeItem(key)
}
