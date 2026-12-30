import { useCallback, useEffect, useRef, useState } from "react"
import { answerFor, FavouriteSync, type FavouriteRef, type FavouriteTransport } from "./favourites"

export type Favourites = {
  /** The customer the list belongs to. Nothing from another scope is ever shown or saved. */
  scope: string | null
  /** `off` has no list to show, `failed` hides the stars and the filter. */
  status: "off" | "loading" | "ready" | "failed"
  /** Offer IDs (`product:sku`) the person marked. Empty until the list is ready. */
  keys: ReadonlySet<string>
  toggle: (ref: FavouriteRef) => void
  failure?: { ref: FavouriteRef; favourite: boolean; message?: string }
  dismissFailure: () => void
  retry: () => void
}

type Loaded = { scope: string; attempt: number; status: "ready" | "failed"; favourites: ReadonlySet<string>; failure?: Favourites["failure"] }
const none: ReadonlySet<string> = new Set()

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
      if (!refs) return setLoaded({ scope, attempt, status: "failed", favourites: none })
      current = new FavouriteSync(refs, transport.save, change =>
        setLoaded(previous => previous?.scope === scope ? { ...previous, favourites: change.favourites, failure: change.failure ?? previous.failure } : previous))
      sync.current = current
      setLoaded({ scope, attempt, status: "ready", favourites: current.favourites })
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
  return {
    scope,
    status: !scope || !transport ? "off" : answered?.status ?? "loading",
    keys: answered?.status === "ready" ? answered.favourites : none,
    toggle,
    failure: answered?.failure,
    dismissFailure: () => setLoaded(previous => previous?.failure ? { ...previous, failure: undefined } : previous),
    retry: () => setAttempt(n => n + 1),
  }
}
