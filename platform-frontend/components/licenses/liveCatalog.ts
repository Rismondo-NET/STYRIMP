import { useEffect, useState } from "react"
import type { LicenseCatalog } from "./catalog"

// A response belongs to exactly one scope, including while switching customers or retrying.
export function useLicenseCatalog(audience: "admin" | "customer", customerId?: string | null) {
  const [attempt, setAttempt] = useState(0)
  const [loaded, setLoaded] = useState<{ path: string; attempt: number; catalog: LicenseCatalog | null }>()
  const prefix = audience === "admin" ? "/api/v1/admin" : "/api/v1"
  const path = customerId ? `${prefix}/customers/${encodeURIComponent(customerId)}/licenses/catalog` : null

  useEffect(() => {
    if (!path) return
    const controller = new AbortController()
    async function read(url: string) {
      let catalog: LicenseCatalog | null = null
      try {
        const response = await fetch(url, { cache: "no-store", signal: controller.signal })
        if (response.ok) {
          const data = await response.json() as LicenseCatalog
          if (Array.isArray(data?.items) && data.market) catalog = data
        }
      } catch {
        // The shop shows a retry button without blocking subscriptions or previously saved drafts.
      }
      if (!controller.signal.aborted) setLoaded({ path: url, attempt, catalog })
    }
    void read(path)
    return () => controller.abort()
  }, [path, attempt])

  return {
    catalog: loaded?.path === path && loaded.attempt === attempt ? loaded.catalog : undefined,
    retry: () => setAttempt(n => n + 1),
  }
}
