"use client"

import { useEffect, useEffectEvent, useState } from "react"
import { usePathname, useRouter } from "next/navigation"
import { formatDateTime } from "@/lib/datetime"
import { observeInventory, refreshWindow, type Area, type UpdateState } from "@/lib/inventory-refresh"

type Props = { customerId?: string | null; admin?: boolean; area: Area; at?: string | null; preview?: boolean; reload?: () => void }

function useInventoryRefresh({ area, customerId, admin, at, preview, reload }: Props) {
  const router = useRouter()
  const path = usePathname()
  const [check] = useState(refreshWindow)
  const [state, setState] = useState<UpdateState>("idle")
  const update = useEffectEvent(() => reload ? reload() : router.refresh())
  useEffect(() => {
    if (!customerId || preview || path.startsWith("/preview")) return
    return observeInventory(check, area, at, async () => {
      const response = await fetch(`/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(customerId)}/${area}/refresh`, { method: "POST", cache: "no-store" })
      if (!response.ok) throw new Error("Refresh failed")
      return response.json()
    }, setState, () => update())
  }, [admin, area, at, check, customerId, path, preview])
  return state
}

function Status(props: Props) {
  const state = useInventoryRefresh(props)
  if (state === "idle") return null
  return <span className="table-secondary-text" role="status"> {state === "updating" ? "Updating…" :
    props.at ? `Could not update. Showing data from ${formatDateTime(props.at)}.` : "Could not update. Try again later."}</span>
}

export default function InventoryUpdate(props: Props) {
  return props.customerId && !props.preview ? <Status key={`${props.customerId}:${props.area}`} {...props} /> : null
}
