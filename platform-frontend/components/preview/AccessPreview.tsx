"use client"

import { useState } from "react"
import { buildClientSecretsFixture, createClientSecretsFixtureRequest } from "./client-secrets-request"
import { customerRedirects } from "@/lib/general-settings"
import { autopilotCustomers } from "./fixtures"
import { CustomerAccess } from "@/components/access/CustomerAccess"
import Guests from "@/components/access/Guests"
import AccessRequests from "@/components/access/AccessRequests"
import CustomerSignIn from "@/components/access/CustomerSignIn"
import { signInPath, type Action, type Person, type State } from "@/lib/access-requests"

export function accessFixture(mode: string, initial: ReturnType<typeof buildClientSecretsFixture>, rows: readonly { id: string; name: string; status: string }[] = autopilotCustomers): typeof fetch {
  const credentials = createClientSecretsFixtureRequest(initial)
  let configured = initial.credentials[2].configured
  let clientId = initial.credentials[2].clientId
  const customers = rows.map((c, i) => ({
    id: c.id, name: c.name, status: c.status, enabled: (configured || mode === "unreadable") && i === 0, paused: mode === "paused" || (i === 1 && configured && mode !== "ready" && mode !== "stale"),
  }))
  const states: State[] = ["Pending", "Pending", "Approved", "Suspended", "Rejected", "Revoked"]
  const people = Array.from({ length: mode === "empty" ? 0 : mode === "pages" ? 111 : states.length }, (_, i): Person => {
    const customer = autopilotCustomers[0]
    const status = states[i] ?? "Pending"
    const linked = ["Approved", "Suspended"].includes(status)
    return {
      id: String(i + 1), customerId: customer.id, customer: customer.name, tenantId: customer.tenantId,
      displayName: ["Example Analyst", "Example Operator", "Example Manager", "Example Reader", "Example Viewer", "Example User"][i] ?? `Test account ${i + 1}`,
      email: `person${i + 1}@example.test`, objectId: "00000000-0000-0000-0000-" + String(i + 1).padStart(12, "0"),
      status, role: linked ? "Customer.Viewer" : null, guestBlocked: linked, wasGuest: linked,
      userId: linked ? "user-" + i : null, mayRequestChanges: i === 2, revision: "initial", decidedAt: null,
      requestedAt: new Date(Date.UTC(2026, 11, 24, 10, -i)).toISOString(), lastSignInAt: "2026-12-24T11:16:00Z",
    }
  })
  const guests = Array.from({ length: mode === "pages" ? 111 : 4 }, (_, i) => {
    const c = autopilotCustomers[i === 3 ? 1 : 0]
    return { id: "guest-" + i, customerId: c.id, customer: c.name, customerStatus: c.status, paused: customers.find(row => row.id === c.id)?.paused ?? false,
      displayName: "Example Guest " + (i + 1), email: `guest${i + 1}@example.test`, entraOid: "guest-00" + i,
      suspendedAt: (i === 3 ? "2026-12-29T10:00:00Z" : null) as string | null }
  })
  let stale = mode === "stale"
  let reads = 0
  let newGuests = mode === "ready"
  return async (input, init) => {
    if (mode === "denied" || mode === "failed") return new Response(null, { status: mode === "denied" ? 403 : 500 })
    if (mode === "loading") await new Promise(resolve => setTimeout(resolve, 3000))
    const { pathname, searchParams: params } = new URL(String(input), "https://example.test")
    if (pathname.startsWith("/api/v1/admin/client-secrets")) {
      if (mode === "validation-error" && !stale) {
        stale = true
        return Response.json({ message: "Microsoft rejected the secret. Check its value and try again." }, { status: 400 })
      }
      const result = await credentials(input, init)
      if (result.ok) {
        const app = (await result.clone().json()).credentials[2]
        configured = app.configured
        clientId = app.clientId
      }
      return result
    }
    if (init?.method === "POST") {
      const body = JSON.parse(String(init.body))
      const conflict = stale
      stale = false
      const guest = guests.find(g => pathname === signInPath + "/" + g.customerId + "/guests/" + g.id)
      if (guest) {
        if (mode === "save-failed") return new Response(null, { status: 500 })
        if (guest.suspendedAt !== body.expectedSuspendedAt) return new Response(null, { status: 409 })
        guest.suspendedAt = body.suspended ? "2026-12-30T10:00:00Z" : null
        return new Response(null, { status: conflict ? 409 : 204 })
      }
      const [, id, change] = pathname.match(/identities\/([^/]+)\/([^/]+)/) ?? []
      const person = people.find(p => p.id === id)
      if (person) {
        const next: Record<Action, State> = { approve: "Approved", reject: "Rejected", "change-role": "Approved",
          suspend: "Suspended", reactivate: "Approved", revoke: "Revoked", "return-to-guest": "Revoked", "allow-request": "Pending" }
        person.status = conflict ? "Rejected" : next[change as Action]
        person.revision += "1"
        person.role = ["Approved", "Suspended"].includes(person.status) ? body.role ?? person.role : null
        if (change === "approve" || change === "change-role") person.mayRequestChanges = Boolean(body.mayRequestChanges ?? person.mayRequestChanges)
        else if (["reject", "revoke", "return-to-guest"].includes(change)) person.mayRequestChanges = false
        if (person.status === "Approved") {
          person.userId ??= body.guestId || "new"
          person.wasGuest = person.guestBlocked = Boolean(body.guestId || person.wasGuest)
        }
        if (change === "return-to-guest") person.guestBlocked = false
      } else {
        const customer = customers.find(c => pathname === signInPath + "/" + c.id)
        if (customer) customer.enabled = body.enabled
        else if (pathname.endsWith("/new-guests") && !conflict) newGuests = body.enabled
      }
      return new Response(null, { status: conflict ? 409 : 204 })
    }
    if (pathname === signInPath && mode === "reload-failed" && !customers[0].enabled)
      return new Response(null, { status: 503 })
    if (pathname === signInPath && mode === "replaced")
      clientId = "00000000-0000-0000-0000-" + String(++reads + 5).padStart(12, "0")
    if (pathname === signInPath) return Response.json({ configured, clientId, appProblem: mode === "unreadable" ? mode : configured ? null : "missing", newGuests, paused: mode === "paused" || customers.some(c => c.paused), pending: people.filter(p => p.status === "Pending").length,
      customers: customers.map(c => ({ ...c,
        hasCustomerAccounts: people.some(p => p.customerId === c.id && p.status === "Approved"),
        hasGuestAccounts: guests.some(g => g.customerId === c.id && !g.suspendedAt),
        lastSignInSeen: people.find(p => p.customerId === c.id)?.lastSignInAt ?? null,
        lastRequestSeen: people.find(p => p.customerId === c.id)?.requestedAt ?? null,
        guests: guests.filter(g => g.customerId === c.id).length,
        suspendedGuests: guests.filter(g => g.customerId === c.id && g.suspendedAt).length, pending: people.filter(p => p.customerId === c.id && p.status === "Pending").length,
        approved: people.filter(p => p.customerId === c.id && p.status === "Approved").length })) })
    if (pathname === signInPath + "/guests") {
      const matches = guests.filter(g => (!params.has("customerId") || g.customerId === params.get("customerId")) &&
        [g.displayName, g.email, g.customer, g.entraOid].join(" ").toLowerCase().includes(params.get("search")?.toLowerCase() ?? ""))
      const suspended = matches.filter(g => g.suspendedAt).length
      const state = params.get("state")
      const key = params.get("sort") || "displayName"
      const field = (g: typeof guests[number]) => key === "state" ? String(!!g.suspendedAt) : String(g[key as keyof typeof g])
      const rows = matches.filter(g => state === "all" || !!g.suspendedAt === (state === "suspended"))
        .sort((a, b) => field(a).localeCompare(field(b)) * (params.get("direction") === "desc" ? -1 : 1))
      const start = Number(params.get("cursor"))
      return Response.json({ items: rows.slice(start, start + 50), total: rows.length,
        counts: { all: matches.length, active: matches.length - suspended, suspended },
        nextCursor: start + 50 < rows.length ? String(start + 50) : null })
    }
    if (pathname.endsWith("/guests")) return Response.json([{ id: "guest", displayName: "Example Guest", email: "person1@example.test", entraOid: "guest-001" }])
    const matches = people.filter(p => (!params.has("customerId") || p.customerId === params.get("customerId")) &&
      (!params.has("id") || p.id === params.get("id")) &&
      [p.displayName, p.email, p.customer, p.objectId].join(" ").toLowerCase().includes(params.get("search")?.toLowerCase() ?? ""))
    const counts: Record<string, number> = {}
    for (const p of matches) counts[p.status] = (counts[p.status] ?? 0) + 1
    const state = params.get("state")
    const filtered = matches.filter(p => !state || p.status === state || (state === "Closed" && ["Rejected", "Revoked"].includes(p.status)))
    const offset = filtered.findIndex(p => p.id === params.get("beforeId")) + 1
    return Response.json({ items: filtered.slice(offset, offset + 50), more: filtered.length > offset + 50, counts })
  }
}

export default function AccessPreview({ settings, mode, customerId, guests }: { settings: boolean; guests?: boolean; mode: string; customerId?: string }) {
  const [initial] = useState(() => buildClientSecretsFixture(["missing", "validation-error", "unreadable"].includes(mode) ? mode : "configured"))
  const [request] = useState(() => accessFixture(mode, initial))
  const redirects = customerRedirects({
    consoleAddress: "https://console.example.test", revision: "preview", version: null,
    values: { externalHostname: "access.example.test", customerHostname: "customers.example.test", deviceChanges: false, backgroundJobs: true },
    lastResult: null, pending: false, recovering: false, dnsNames: null,
  })
  if (mode === "shared") return <>
    <CustomerAccess id={autopilotCustomers[0].id} tenant={autopilotCustomers[0].tenantId} request={request} preview />
    <CustomerSignIn customers={autopilotCustomers} initial={{ ...initial, rotationEnabled: false }} redirects={redirects} request={request} preview />
  </>
  if (guests) return <Guests userId="preview" customerId={customerId} request={request} preview />
  return settings ? <CustomerSignIn customers={autopilotCustomers} initial={initial} redirects={redirects} request={request} preview /> :
    <AccessRequests userId="preview" customerId={customerId} request={request} preview />
}
