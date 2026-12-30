// A person's favourite licenses for one customer. The server keeps them, nothing is stored in the browser.

export type FavouriteRef = { productId: string; skuId: string }
/** Saved, or not saved with an optional plain-language reason from the server. */
export type SaveResult = { ok: true } | { ok: false; message?: string }
export type FavouriteTransport = {
  /** `null` when the list could not be read. */
  load(signal: AbortSignal): Promise<FavouriteRef[] | null>
  /** Saved offers that have left the price list. They still count toward the limit. `null` when they could not be read. */
  loadUnavailable?(signal: AbortSignal): Promise<FavouriteRef[] | null>
  save(ref: FavouriteRef, favourite: boolean): Promise<SaveResult>
}
/** The most offers one person can keep for one customer. The server enforces it. */
export const favouriteLimit = 200
export type FavouriteChange = { favourites: ReadonlySet<string>; failure?: { ref: FavouriteRef; favourite: boolean; message?: string } }

export const favouriteKey = (ref: FavouriteRef) => `${ref.productId}:${ref.skuId}`

export function favouritesPath(audience: "admin" | "customer", customerId: string) {
  return `${audience === "admin" ? "/api/v1/admin" : "/api/v1"}/customers/${encodeURIComponent(customerId)}/licenses/favourites`
}

type Fetch = (input: string, init?: RequestInit) => Promise<Pick<Response, "ok" | "status" | "json">>

/** The real transport. A 400 or 409 carries a plain message from the server that is safe to show. */
export function liveFavourites(path: string, request: Fetch = (input, init) => fetch(input, init)): FavouriteTransport {
  async function read(address: string, signal: AbortSignal) {
    try {
      const response = await request(address, { cache: "no-store", signal })
      if (!response.ok) return null
      const data = await response.json() as { items?: unknown }
      if (!Array.isArray(data?.items)) return null
      const refs = data.items.filter((item): item is FavouriteRef => typeof item?.productId === "string" && typeof item?.skuId === "string")
      return refs.length === data.items.length ? refs : null
    } catch {
      return null
    }
  }
  return {
    load: signal => read(path, signal),
    loadUnavailable: signal => read(path + "?view=unavailable", signal),
    async save(ref, favourite) {
      try {
        const response = await request(path, {
          method: favourite ? "PUT" : "DELETE", cache: "no-store",
          headers: { "Content-Type": "application/json" }, body: JSON.stringify({ productId: ref.productId, skuId: ref.skuId }),
        })
        if (response.ok) return { ok: true }
        if (response.status === 400 || response.status === 409) {
          const body = await response.json().catch(() => null) as { message?: unknown } | null
          if (typeof body?.message === "string" && body.message.length <= 300) return { ok: false, message: body.message }
        }
      } catch {
        // A network failure is reported like any other failed save.
      }
      return { ok: false }
    },
  }
}

/**
 * What the person sees changes at once. Writes for one offer go out one at a time and always carry the
 * latest choice, so a quick double click ends on the state on screen. A failed write puts that offer back to
 * what the server last confirmed. After `dispose` (another customer was chosen) the last choice is still
 * saved for its own customer, but nothing on screen changes any more.
 */
export class FavouriteSync {
  #confirmed: Set<string>
  #shown: Set<string>
  #busy = new Set<string>()
  #disposed = false
  #save: FavouriteTransport["save"]
  #notify: (change: FavouriteChange) => void

  constructor(initial: Iterable<FavouriteRef>, save: FavouriteTransport["save"], notify: (change: FavouriteChange) => void) {
    this.#confirmed = new Set([...initial].map(favouriteKey))
    this.#shown = new Set(this.#confirmed)
    this.#save = save
    this.#notify = notify
  }

  get favourites(): ReadonlySet<string> {
    return new Set(this.#shown)
  }

  toggle(ref: FavouriteRef) {
    if (this.#disposed) return
    const key = favouriteKey(ref)
    if (this.#shown.has(key)) this.#shown.delete(key)
    else this.#shown.add(key)
    this.#notify({ favourites: this.favourites })
    if (!this.#busy.has(key)) void this.#pump(ref, key)
  }

  dispose() {
    this.#disposed = true
  }

  async #pump(ref: FavouriteRef, key: string) {
    this.#busy.add(key)
    try {
      for (;;) {
        const wanted = this.#shown.has(key)
        if (wanted === this.#confirmed.has(key)) return
        let result: SaveResult
        try {
          result = await this.#save(ref, wanted)
        } catch {
          result = { ok: false }
        }
        if (result.ok) {
          if (wanted) this.#confirmed.add(key)
          else this.#confirmed.delete(key)
        } else {
          if (this.#confirmed.has(key)) this.#shown.add(key)
          else this.#shown.delete(key)
          if (!this.#disposed) this.#notify({ favourites: this.favourites, failure: { ref, favourite: wanted, message: result.message } })
          return
        }
      }
    } finally {
      this.#busy.delete(key)
    }
  }
}

/** An answer counts only for the customer and attempt it was asked for. Anything else, such as a late answer for the customer left behind, is ignored. */
export function answerFor<T extends { scope: string; attempt: number }>(answer: T | undefined, scope: string | null, attempt: number) {
  return answer && scope !== null && answer.scope === scope && answer.attempt === attempt ? answer : undefined
}

/** The message under the filters after a write failed. The server's own plain message wins. */
export function failureMessage(title: string, favourite: boolean, message?: string) {
  return message || `Could not ${favourite ? "add" : "remove"} ${title} ${favourite ? "to" : "from"} favourites. Your list is unchanged. Try again.`
}

export type Removal = { removed: FavouriteRef[]; failed: FavouriteRef[]; message?: string }

/** Takes several saved offers off the list one by one. Every failure is collected, so a later success never hides an earlier one. */
export async function removeAll(save: FavouriteTransport["save"], refs: readonly FavouriteRef[], onRemoved?: (ref: FavouriteRef) => void): Promise<Removal> {
  const result: Removal = { removed: [], failed: [] }
  for (const ref of refs) {
    let answer: SaveResult
    try {
      answer = await save(ref, false)
    } catch {
      answer = { ok: false }
    }
    if (answer.ok) {
      result.removed.push(ref)
      onRemoved?.(ref)
    } else {
      result.failed.push(ref)
      result.message ??= answer.message
    }
  }
  return result
}

/** One sentence for the whole run, or nothing when everything was removed. It never says "unchanged" when something was removed. */
export function removalFailure({ removed, failed, message }: Removal) {
  if (!failed.length) return undefined
  const total = removed.length + failed.length
  if (!removed.length) return total === 1 ? message : `Could not remove ${total === 2 ? "either of the two" : `any of the ${total}`} favourites. Your list is unchanged. Try again.${message ? " " + message : ""}`
  return `Removed ${removed.length} of ${total}. ${failed.length === 1 ? "The other one is" : `The other ${failed.length} are`} still saved. Try again.${message ? " " + message : ""}`
}

/** The status line after a run, naming what was removed. */
export function removalNotice(removed: number) {
  return removed === 1 ? "Removed from favourites." : `Removed ${removed} favourites.`
}

