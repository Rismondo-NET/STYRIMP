"use client"

import { useMemo } from "react"
import { useSearchParams } from "next/navigation"
import ActivityPage from "@/components/ActivityPage"
import PortalShell from "@/components/PortalShell"
import { buildPreviewMe } from "@/components/licenses/preview-fixtures"
import { visibleAreas, type ActivityItem } from "@/lib/activity"
import { everyCustomer } from "@/lib/customer-selection"
import { customerCanView } from "@/lib/roles"
import { autopilotCustomers } from "./fixtures"

const examples: Omit<ActivityItem, "id" | "createdAt">[] = [
  { actor: "Ava Richter", area: "licenses", message: "Recorded a license request.", result: "success", target: "Seat change · Example suite · 5 seats", requestId: "preview-request", destination: "orders" },
  { actor: "Robin Admin", area: "devices", message: "Requested device registration.", result: "requested", target: "12 devices", destination: "devices" },
  { actor: "System", area: "devices", message: "Could not sync the device inventory.", result: "failure", target: null, destination: "devices" },
  { actor: "Robin Admin", area: "users", message: "Changed a user’s role.", result: "success", target: "Noah Fischer", destination: null },
  { actor: "Robin Admin", area: "licenses", message: "Synced subscriptions.", result: "success", target: null, destination: "subscriptions" },
  { actor: "Ava Richter", area: "devices", message: "A device upload failed validation.", result: "failure", target: "3 devices", destination: "devices" },
  { actor: "Robin Admin", area: "customers", message: "Changed access to services.", result: "success", target: null, destination: "overview" },
]

// Keep all preview requests local, including filters, retries and later pages.
function previewRequest(visible: string[], failNext: boolean): typeof fetch {
  return async input => {
    const { pathname, searchParams } = new URL(String(input), "http://preview.invalid")
    const admin = pathname === "/api/v1/admin/activity"
    const cursor = Number(searchParams.get("cursor"))
    if (cursor && failNext) {
      failNext = false
      return Response.json({}, { status: 503 })
    }
    const from = searchParams.get("from")
    const to = searchParams.get("to")
    if (from && to && from >= to) return Response.json({}, { status: 400 })
    const shown = examples.filter((row) => visible.includes(row.area))
    const items = Array.from({ length: shown.length ? 28 : 0 }, (_, i) => {
      const row = shown[i % shown.length]
      const customer = autopilotCustomers[i % 3 === 2 ? 1 : 0]
      return {
        ...row, id: String(i), createdAt: new Date(Date.UTC(2026, 11, 27, 16 - i * 5, (53 - i) % 60, i * 2)).toISOString(),
        actor: !admin && row.actor === "Robin Admin" ? "Your partner" : row.actor,
        customerId: admin ? customer.id : undefined, customerName: admin ? customer.name : undefined,
      }
    }).filter((row) =>
      (["customerId", "area", "result"] as const).every((key) => !searchParams.get(key) || row[key] === searchParams.get(key)) &&
      row.actor.toLowerCase().includes(searchParams.get("actor")?.toLowerCase() ?? "") &&
      [row.actor, row.target].some(text => text?.toLowerCase().includes(searchParams.get("search")?.toLowerCase() ?? "")) &&
      (!from || row.createdAt >= from) && (!to || row.createdAt < to))
    return Response.json({ items: items.slice(cursor, cursor + 10), nextCursor: items.length > cursor + 10 ? String(cursor + 10) : null })
  }
}

const failedRequest: typeof fetch = async () => Response.json({}, { status: 503 })
const emptyRequest: typeof fetch = async () => Response.json({ items: [], nextCursor: null })

export default function ActivityPreview() {
  const params = useSearchParams()
  const variant = params.get("variant") === "admin" ? "admin" : "customer"
  const me = buildPreviewMe(variant, "approval_required")
  if (variant === "customer" && params.get("role")) me.roles = [`Customer.${params.get("role")}`]
  const chosen = params.get("customerId")
  const customerId = variant === "customer" ? me.customerId : chosen === everyCustomer ? undefined : chosen
  const state = params.get("state")
  const roles = me.roles.join()
  const { access, request } = useMemo(() => {
    const list = roles.split(",")
    const access = { licensesEnabled: customerCanView(list, "licenses"), azureEnabled: customerCanView(list, "licenses"), autopilotEnabled: customerCanView(list, "devices") }
    return { access, request: previewRequest(visibleAreas({ variant, roles: list, ...access }).map(([key]) => key), state === "retry") }
  }, [variant, roles, state])
  return <PortalShell preview variant={variant} active="activity" allCustomers me={me} customerId={customerId} customers={autopilotCustomers} {...access}>
    <ActivityPage preview variant={variant} roles={me.roles} customerId={customerId}
      {...access} request={state === "empty" ? emptyRequest : state === "error" ? failedRequest : request} />
  </PortalShell>
}
