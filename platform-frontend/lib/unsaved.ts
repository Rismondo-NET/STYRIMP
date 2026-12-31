import type { GeneralValues } from "./general-settings"
import type { NotificationForm } from "./notifications"

/**
 * Compares every field of what a form holds with the saved values, so a field added to a form needs no change here.
 * A missing field and an undefined one are the same.
 */
export function differs(typed: unknown, saved: unknown): boolean {
  if (Object.is(typed, saved)) return false
  if (!typed || !saved || typeof typed !== "object" || typeof saved !== "object") return true
  const a = typed as Record<string, unknown>, b = saved as Record<string, unknown>
  return Object.keys({ ...a, ...b }).some(key => differs(a[key], b[key]))
}

/** A new read of the saved values replaces only the fields nobody changed on this page. */
export function rebase<T extends object>(typed: T, previous: T, next: T): T {
  let result = typed
  for (const key of Object.keys(next) as (keyof T)[])
    if (!differs(typed[key], previous[key]) && differs(typed[key], next[key])) result = { ...result, [key]: next[key] }
  return result
}

/** Host names are saved trimmed and in lower case. An unset customer host is an empty field. */
export function generalDiffers(typed: GeneralValues, saved: GeneralValues) {
  const values = (from: GeneralValues) => ({ ...from, externalHostname: from.externalHostname.trim().toLowerCase(),
    customerHostname: (from.customerHostname ?? "").trim().toLowerCase() })
  return differs(values(typed), values(saved))
}

/** The order of recipients has no meaning. Removing one and adding it again is no change. */
export function mailDiffers(typed: NotificationForm, saved: NotificationForm) {
  const values = (from: NotificationForm) => ({ ...from, recipients: [...from.recipients].sort() })
  return differs(values(typed), values(saved))
}
