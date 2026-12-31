"use client"

import { useCallback, useLayoutEffect, useRef } from "react"

const ends = ["styrimp:signing-out", "styrimp:sign-in-ended", "pagehide"]

/**
 * One abort signal for each save. Sign-out, an ended sign-in, leaving the page and unmount cancel it, and a form
 * calls cancel when its input is discarded. Check the signal after every await: a cancelled save sends nothing more
 * and changes nothing. A request that already left still finishes. release frees the form and must keep its identity.
 */
export function useSaveRun(release: () => void) {
  const run = useRef<AbortController>(undefined)

  const cancel = useCallback(() => {
    if (!run.current) return
    run.current.abort()
    run.current = undefined
    release()
  }, [release])

  useLayoutEffect(() => {
    ends.forEach(name => window.addEventListener(name, cancel))
    return () => {
      ends.forEach(name => window.removeEventListener(name, cancel))
      run.current?.abort()
      run.current = undefined
    }
  }, [cancel])

  const start = useCallback(() => {
    run.current?.abort()
    run.current = new AbortController()
    return run.current.signal
  }, [])

  return { start, cancel }
}
