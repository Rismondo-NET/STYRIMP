"use client"

import { createContext, useContext, useLayoutEffect, useRef } from "react"

import type { GuardRegistry, GuardState } from "@/lib/backdrop-dismiss"

export type { GuardRegistry, GuardState }

export const OverlayGuardContext = createContext<GuardRegistry | null>(null)

/**
 * Rendered anywhere inside a drawer or dialog, it tells the surrounding overlay what the content holds.
 * `busy` blocks a backdrop click while a save runs. `dirty` says input, a chosen action or a pending
 * confirmation would be lost: true keeps the overlay open, false (a finished save, a filter) lets it close.
 * false speaks for every field in the overlay. Leave `dirty` out if another part holds input of its own.
 */
export function OverlayGuard({ busy, dirty }: GuardState) {
  const registry = useContext(OverlayGuardContext)
  const id = useRef(Symbol("overlay-guard"))
  // Before the next click can arrive.
  useLayoutEffect(() => {
    if (!registry) return
    const key = id.current
    registry.set(key, { busy, dirty })
    return () => { registry.delete(key) }
  }, [registry, busy, dirty])
  return null
}
