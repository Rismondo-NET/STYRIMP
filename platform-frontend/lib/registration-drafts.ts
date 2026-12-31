import type { Mode, Row } from "./registration.ts"

export type RegistrationDraft = {
  label: string; target: string; name: string; mode: Mode; reuse: boolean; rows: Row[]
  undo?: { rows: Row[]; label: string }; unknown: boolean; retryAt: number
}

// Unsent device registrations, per customer and user. In memory only: hardware hashes and serial numbers
// are not written to browser storage, and a reload or sign-out drops them after the browser's warning.
const drafts = new Map<string, RegistrationDraft>()
const warn = (event: BeforeUnloadEvent) => { event.preventDefault(); event.returnValue = true }

export const registrationDrafts = {
  get: (key: string) => drafts.get(key),
  keep(key: string, draft: RegistrationDraft | undefined) {
    if (draft) drafts.set(key, draft)
    else drafts.delete(key)
    if (typeof window === "undefined") return
    if (drafts.size) window.addEventListener("beforeunload", warn)
    else window.removeEventListener("beforeunload", warn)
  },
}
