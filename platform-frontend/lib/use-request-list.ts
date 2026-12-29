"use client"

import { useState } from "react"
import { requestView, type RequestSender, type View } from "@/components/licenses/RequestsTable"
import { useRequestPages } from "@/components/licenses/useRequestPages"

type Scope = {
  audience: "admin" | "customer"
  customerId?: string
  azure?: boolean
  requestId?: string | null
  send?: RequestSender
  enabled?: boolean
}

// The Azure workspace starts with all statuses. Orders keeps its filters in the address.
export function useRequestList({ audience, customerId, azure, requestId, send, enabled }: Scope, initial?: View) {
  const [view, setView] = useState(() => initial ?? requestView({}, "all"))
  const base = customerId == null ? "/api/v1/admin/requests/"
    : `/api/v1/${audience === "admin" ? "admin/" : ""}customers/${encodeURIComponent(customerId)}/${azure ? "azure" : "licenses"}/actions/`
  // Preview identifiers are fictional. A damaged production link should still load the list.
  const valid = requestId && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(requestId)
    && requestId !== "00000000-0000-0000-0000-000000000000"
  const linked = requestId && (send || valid) ? requestId : undefined
  const server = useRequestPages(base, view, linked, send, enabled)
  return { view, setView, server }
}
