"use client"

import type { ManualSteps } from "@/lib/change-requests"
import { useState } from "react"
import ChangeRequestsPage from "@/components/change-requests/ChangeRequestsPage"
import { changeRequestsPreview } from "./change-requests-request"

export default function ChangeRequestsPreview({ audience, state, customerId, initial, guides }: { guides?: ManualSteps; audience: "admin" | "customer"; state: string | null; customerId?: string; initial?: { status?: string; search?: string; kind?: string } }) {
  const [send] = useState(() => changeRequestsPreview(state, audience))
  return <ChangeRequestsPage userId={audience === "customer" ? "user-preview-customer" : "user-preview-admin"} audience={audience} guides={guides}
    customerId={audience === "customer" ? "cust-1" : customerId} canCreate={audience === "customer"} initial={initial} send={send} />
}
