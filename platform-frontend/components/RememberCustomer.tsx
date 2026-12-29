"use client"

import { useEffect } from "react"
import { useSearchParams } from "next/navigation"
import { customerCookie } from "@/lib/customer-selection"
import { ADMIN_PREFIX } from "@/lib/navigation"

export default function RememberCustomer({ userId, customerId }: { userId: string; customerId: string }) {
  const query = useSearchParams()
  useEffect(() => {
    document.cookie = `${customerCookie(userId)}=${encodeURIComponent(customerId)}; Path=${ADMIN_PREFIX}; SameSite=Lax${location.protocol === "https:" ? "; Secure" : ""}`
    // The address names the customer too, so a choice in another tab never changes what this tab works on.
    // Next.js follows history changes only after its own effects have run, hence the timer.
    const timer = setTimeout(() => {
      const url = new URL(location.href)
      if (url.searchParams.has("customerId")) return
      url.searchParams.set("customerId", customerId)
      window.history.replaceState(null, "", url)
    })
    return () => clearTimeout(timer)
  }, [userId, customerId, query])
  return null
}
