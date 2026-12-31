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
// `request` is the last request whose answer may still change the draft.
type Entry = { draft?: RegistrationDraft; request?: symbol; sending?: boolean; answer?: RegistrationAnswer & { id: symbol } }

// The web server gives up on the API after five minutes, so no answer normally takes this long.
export const answerLimit = 6 * 60_000

// Unsent device registrations and requests in progress, per customer and user. In memory only: hardware hashes
// and serial numbers are not written to browser storage. A reload warns first, and signing out drops everything.
const entries = new Map<string, Entry>()
const listeners = new Set<() => void>()
let user: string | undefined
let session = 0
// The sign-in ended. The drafts stay hidden until the same person is confirmed again.
let held = false
let channel: BroadcastChannel | undefined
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

// A new session: every mounted editor starts again, and what an old one still writes is refused.
function renew(hide: boolean) {
  held = hide
  session++
  changed()
}

function drop() {
  entries.clear()
  renew(false)
}

// Sign-out, here and in every other tab. The message says nothing about the person or the drafts.
function clear() {
  connect()
  channel?.postMessage("signed-out")
  drop()
}

// Only the server can say who is signed in now. A page from the browser's cache cannot.
async function confirm() {
  if (!held) return
  try {
    const response = await fetch("/api/me", { cache: "no-store" })
    if (!response.ok) return
    const { userId } = await response.json()
    if (!held) return
    if (userId === user) renew(false)
    else clear()
  } catch {
    // Still signed out.
  }
}

function connect() {
  if (channel || typeof window === "undefined" || typeof BroadcastChannel === "undefined") return
  channel = new BroadcastChannel("styrimp-sign-out")
  channel.onmessage = drop
  // Node, in the tests, would wait for an open channel.
  ;(channel as { unref?: () => void }).unref?.()
  window.addEventListener("styrimp:sign-in-ended", () => { if (!held && entries.size) renew(true) })
  window.addEventListener("focus", () => void confirm())
}

export const registrationDrafts = {
  subscribe(listener: () => void) {
    connect()
    listeners.add(listener)
    return () => { listeners.delete(listener) }
  },
  get: (key: string) => held ? undefined : entries.get(key),
  /** Something is kept out of sight until the same person signs in again. */
  hidden: () => held && [...entries.values()].some(entry => entry.draft),
  /** An editor keeps the number it started with and passes it with everything it writes. */
  session: () => session,
  /** What the editor holds. Ignored while the request or its unread answer owns the entry. */
  keep(from: number, key: string, draft: RegistrationDraft | undefined) {
    if (from !== session || held) return
    const entry = entries.get(key)
    if (!entry?.sending && !entry?.answer && !same(entry?.draft, draft)) set(key, { draft, request: entry?.request })
  },
  /**
   * Starts a request. The returned function files its answer. Without an answer in time the outcome is unknown;
   * a later answer still counts as long as the draft is locked for this request.
   */
  send(from: number, key: string, draft: RegistrationDraft) {
    if (from !== session || held) return
    const request = Symbol("request")
    const file = (answer: RegistrationAnswer) => {
      const entry = entries.get(key)
      if (entry?.request !== request || !(entry.sending || entry.draft?.unknown)) return
      set(key, { draft: answer.draft, request: answer.draft?.unknown ? request : undefined, answer: { ...answer, id: Symbol("answer") } })
    }
    const timer = setTimeout(() => file({ draft: { ...draft, unknown: true } }), answerLimit)
    set(key, { draft, request, sending: true })
    return (answer: RegistrationAnswer) => {
      clearTimeout(timer)
      file(answer)
    }
  },
  /** The editor has taken over the answer. */
  read(from: number, key: string) {
    const entry = entries.get(key)
    if (from === session && !held && entry?.answer) set(key, { draft: entry.draft, request: entry.request })
  },
  /** Sign-out. */
  clear,
  /** Drops the drafts of the person who was signed in before. */
  forUser(id: string) {
    if (user !== undefined && user !== id) clear()
    else void confirm()
    user = id
  },
}
