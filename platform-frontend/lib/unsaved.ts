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

// How the settings forms save a field: recipients have no order, text loses the spaces around it.
const trimmed = (value: unknown) => typeof value === "string" ? value.trim() : value
const hostName = (value: unknown) => typeof value === "string" ? value.trim().toLowerCase() : value ?? ""
const saveForms: Record<string, (value: unknown) => unknown> = {
  recipients: value => Array.isArray(value) ? [...value].sort() : value,
  externalHostname: hostName, customerHostname: hostName,
  host: trimmed, from: trimmed, username: trimmed, brandName: trimmed, brandFooter: trimmed,
}
const fieldDiffers = (key: string, a: unknown, b: unknown) => differs(saveForms[key]?.(a) ?? a, saveForms[key]?.(b) ?? b)

/** True when saving the typed values would change something. */
export function formDiffers(typed: object, saved: object) {
  const a = typed as Record<string, unknown>, b = saved as Record<string, unknown>
  return Object.keys({ ...a, ...b }).some(key => fieldDiffers(key, a[key], b[key]))
}

/** A new read of the saved values replaces only the fields nobody changed on this page. */
export function rebase<T extends object>(typed: T, previous: T, next: T): T {
  let result = typed
  for (const key of Object.keys(next) as (keyof T & string)[])
    // An unchanged saved value leaves the field as it is, so a space just typed stays.
    if (differs(previous[key], next[key]) && !fieldDiffers(key, typed[key], previous[key]) && differs(typed[key], next[key]))
      result = { ...result, [key]: next[key] }
  return result
}
