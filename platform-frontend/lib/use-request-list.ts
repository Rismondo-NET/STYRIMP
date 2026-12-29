"use client"

import { useCallback, useEffect, useRef, useState, type SetStateAction } from "react"
import { usePathname, useRouter } from "next/navigation"

export function useRequestList<T>(rows?: T[] | null, localPath?: string | null) {
  const router = useRouter()
  const path = usePathname()
  const [previous, setPrevious] = useState(rows)
  const [polled, setPolled] = useState(false)
  const [actions, setActions] = useState(rows ?? [])
  const pending = useRef<AbortController | undefined>(undefined)
  const live = !path.startsWith("/preview") && localPath !== null
  // Replace only the rows on a successful server refresh. Keep dialogs, notes and filters mounted.
  if (rows && previous !== rows) {
    setPrevious(rows)
    setActions(rows)
  }
  useEffect(() => {
    if (!live) return
    const refresh = async () => {
      if (document.hidden || pending.current) return
      if (!localPath) return router.refresh()
      // The Azure page also loads live entitlements. Only poll the local actions.
      const controller = new AbortController()
      pending.current = controller
      try {
        const response = await fetch(localPath, { cache: "no-store", signal: controller.signal })
        if (!response.ok) return
        const data = await response.json()
        if (!controller.signal.aborted && Array.isArray(data)) {
          setActions(data)
          setPolled(true)
        }
      } catch {
        // Keep the last successful list during a transient read failure.
      } finally {
        if (pending.current === controller) pending.current = undefined
      }
    }
    const timer = window.setInterval(refresh, 60_000)
    window.addEventListener("focus", refresh)
    document.addEventListener("visibilitychange", refresh)
    return () => {
      pending.current?.abort()
      pending.current = undefined
      window.clearInterval(timer)
      window.removeEventListener("focus", refresh)
      document.removeEventListener("visibilitychange", refresh)
    }
  }, [live, localPath, router])
  // A read that started before this change would bring the old list back.
  const change = useCallback((update: SetStateAction<T[]>) => {
    pending.current?.abort()
    pending.current = undefined
    setActions(update)
    if (live && !localPath) router.refresh()
  }, [live, localPath, router])
  return [actions, change, previous != null || polled] as const
}
