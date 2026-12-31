import type { Mode, Row } from "./registration.ts"

export type RegistrationDraft = {
  label: string; target: string; name: string; mode: Mode; reuse: boolean; rows: Row[]
  undo?: { rows: Row[]; label: string }; unknown: boolean; retryAt: number
}
/** How a request ended. Without a draft it was accepted, and `result` says what was. */
export type RegistrationAnswer = {
  draft?: RegistrationDraft; error?: string; row?: number
  result?: { id: string; summary: string; completed: boolean }
}
type Entry = { draft?: RegistrationDraft; sending?: symbol; answer?: RegistrationAnswer & { id: symbol } }

// Unsent device registrations and requests in progress, per customer and user. In memory only: hardware hashes
// and serial numbers are not written to browser storage. A reload warns first, and signing out drops everything.
const entries = new Map<string, Entry>()
const listeners = new Set<() => void>()
let user: string | undefined
let session = 0
const warn = (event: BeforeUnloadEvent) => { event.preventDefault(); event.returnValue = true }

function changed() {
  if (typeof window !== "undefined") {
    if ([...entries.values()].some(entry => entry.draft)) window.addEventListener("beforeunload", warn)
    else window.removeEventListener("beforeunload", warn)
  }
  listeners.forEach(listener => listener())
}

function set(key: string, entry: Entry) {
  if (entry.draft || entry.answer) entries.set(key, entry)
  else entries.delete(key)
  changed()
}

const same = (a?: RegistrationDraft, b?: RegistrationDraft) => a === b ||
  Boolean(a && b && (Object.keys(a) as (keyof RegistrationDraft)[]).every(field => a[field] === b[field]))

function clear() {
  entries.clear()
  session++
  changed()
}

export const registrationDrafts = {
  subscribe(listener: () => void) {
    listeners.add(listener)
    return () => { listeners.delete(listener) }
  },
  get: (key: string) => entries.get(key),
  /** Grows when everything is dropped, so that a mounted editor starts again. */
  session: () => session,
  /** What the editor holds. Ignored while the request or its unread answer owns the entry. */
  keep(key: string, draft: RegistrationDraft | undefined) {
    const entry = entries.get(key)
    if (!entry?.sending && !entry?.answer && !same(entry?.draft, draft)) set(key, { draft })
  },
  /** Starts a request. The returned function files its answer, unless the draft was dropped meanwhile. */
  send(key: string, draft: RegistrationDraft) {
    const id = Symbol("request")
    set(key, { draft, sending: id })
    return (answer: RegistrationAnswer) => {
      if (entries.get(key)?.sending === id) set(key, { draft: answer.draft, answer: { ...answer, id } })
    }
  },
  /** The editor has taken over the answer. */
  read(key: string) {
    const entry = entries.get(key)
    if (entry?.answer) set(key, { draft: entry.draft })
  },
  /** Sign-out. */
  clear,
  /** Drops the drafts of the person who was signed in before. */
  forUser(id: string) {
    if (user !== undefined && user !== id) clear()
    user = id
  },
}
