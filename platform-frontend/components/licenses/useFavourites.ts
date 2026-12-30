import { useCallback, useEffect, useRef, useState } from "react"
import { answerFor, FavouriteSync, favouriteKey, removalFailure, removeAll, type FavouriteRef, type FavouriteTransport, type Removal } from "./favourites"

export type Favourites = {
  /** The customer the list belongs to. Nothing from another scope is ever shown or saved. */
  scope: string | null
  /** `off` has no list to show, `failed` hides the stars and the filter. */
  status: "off" | "loading" | "ready" | "failed"
  /** Offer IDs (`product:sku`) the person marked. Empty until the list is ready. */
  keys: ReadonlySet<string>
  toggle: (ref: FavouriteRef) => void
  failure?: { ref: FavouriteRef; favourite: boolean; message?: string }
  /** Saved offers that have left the price list. They are not shown as stars, but they still count toward the limit. */
  unavailable: readonly FavouriteRef[]
  /** Takes them off the list one by one. A failure is reported once for the whole run, and what was removed stays removed. */
  removeUnavailable: (refs: readonly FavouriteRef[]) => Promise<Removal>
  dismissFailure: () => void
  retry: () => void
}

type Loaded = { scope: string; attempt: number; status: "ready" | "failed"; favourites: ReadonlySet<string>; unavailable: readonly FavouriteRef[]; failure?: Favourites["failure"] }
const none: ReadonlySet<string> = new Set()
const noRefs: readonly FavouriteRef[] = []

/** Reads one person's list for one scope and keeps it in step with what the person changes. */
export function useFavourites(scope: string | null, transport: FavouriteTransport | null): Favourites {
  const [attempt, setAttempt] = useState(0)
  const [loaded, setLoaded] = useState<Loaded>()
  const sync = useRef<FavouriteSync | null>(null)

  useEffect(() => {
    if (!scope || !transport) return
    const controller = new AbortController()
    let current: FavouriteSync | null = null
    transport.load(controller.signal).then(refs => {
      if (controller.signal.aborted) return
      if (!refs) return setLoaded({ scope, attempt, status: "failed", favourites: none, unavailable: noRefs })
      current = new FavouriteSync(refs, transport.save, change =>
        setLoaded(previous => previous?.scope === scope ? { ...previous, favourites: change.favourites, failure: change.failure ?? previous.failure } : previous))
      sync.current = current
      setLoaded({ scope, attempt, status: "ready", favourites: current.favourites, unavailable: noRefs })
      // The offers that left the price list are a second read. The stars and the filter never wait for it.
      void transport.loadUnavailable?.(controller.signal)?.then(gone => {
        if (controller.signal.aborted || !gone) return
        setLoaded(previous => previous?.scope === scope && previous.attempt === attempt ? { ...previous, unavailable: gone } : previous)
      })
    })
    return () => {
      controller.abort()
      current?.dispose()
      if (sync.current === current) sync.current = null
    }
  }, [scope, transport, attempt])

  const answered = transport ? answerFor(loaded, scope, attempt) : undefined
  const toggle = useCallback((ref: FavouriteRef) => {
    setLoaded(previous => previous?.failure ? { ...previous, failure: undefined } : previous)
    sync.current?.toggle(ref)
  }, [])
  const removeUnavailable = useCallback(async (refs: readonly FavouriteRef[]): Promise<Removal> => {
    if (!transport || !scope) return { removed: [], failed: [...refs] }
    setLoaded(previous => previous?.failure ? { ...previous, failure: undefined } : previous)
    const result = await removeAll(transport.save, refs, ref => setLoaded(previous =>
      previous?.scope === scope ? { ...previous, unavailable: previous.unavailable.filter(item => favouriteKey(item) !== favouriteKey(ref)) } : previous))
    if (result.failed.length) {
      const message = removalFailure(result)
      setLoaded(previous => previous?.scope === scope ? { ...previous, failure: { ref: result.failed[0], favourite: false, message } } : previous)
    }
    return result
  }, [scope, transport])
  return {
    scope,
    status: !scope || !transport ? "off" : answered?.status ?? "loading",
    keys: answered?.status === "ready" ? answered.favourites : none,
    toggle,
    unavailable: answered?.status === "ready" ? answered.unavailable : noRefs,
    removeUnavailable,
    failure: answered?.failure,
    dismissFailure: () => setLoaded(previous => previous?.failure ? { ...previous, failure: undefined } : previous),
    retry: () => setAttempt(n => n + 1),
  }
}
