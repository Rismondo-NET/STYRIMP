import { useEffect, useSyncExternalStore } from "react"

// The top bar and the page are separate components. While a page saves, the customer must stay the same,
// or the answer would arrive under another one.
let running = 0
const listeners = new Set<() => void>()

function change(by: number) {
  running += by
  listeners.forEach((listener) => listener())
}

export function useBusy(busy: boolean) {
  useEffect(() => {
    if (!busy) return
    change(1)
    return () => change(-1)
  }, [busy])
}

function subscribe(listener: () => void) {
  listeners.add(listener)
  return () => { listeners.delete(listener) }
}

export const useAnyBusy = () => useSyncExternalStore(subscribe, () => running > 0, () => false)
