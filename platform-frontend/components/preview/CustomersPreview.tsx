"use client"

import { useMemo, useRef, useState } from "react"
import AdminCustomersPage from "@/components/AdminCustomersPage"
import PartnerCenterCustomers from "@/components/PartnerCenterCustomers"
import CustomerPage from "@/components/CustomerPage"
import PortalShell from "@/components/PortalShell"
import type { EndServiceReport } from "@/lib/end-service"
import type { CustomerListItem } from "@/types/customers"
import { buildLinks } from "@/lib/navigation"
import type { Customer, Settings } from "@/lib/billing"
import { buildPreviewMe } from "@/components/licenses/preview-fixtures"
import { accessFixture } from "./AccessPreview"
import { buildClientSecretsFixture } from "./client-secrets-request"
import { signInPath, type SignInSettings } from "@/lib/access-requests"
import { discoveryPage } from "./discovery-page"
import { createCustomerFixtureRequest } from "./customer-request"
import { addedNotice, type Setup } from "@/lib/partner-overview"
import { autopilotCustomers, customerUsers, previewScope, softwareCustomers } from "./fixtures"

const settings: Settings = { market: "AT", currency: "EUR", markupPercent: 12.5, azureMarkupPercent: 10, month: "2026-12-01", countries: { AT: "Austria", DE: "Germany", FR: "France" } }
const pricing: Customer[] = softwareCustomers.map(({ id, name }, index) => {
  const own = index ? { market: "DE", markupPercent: 0 } : { market: null, markupPercent: null }
  return { id, name, enabled: !index, azureEnabled: !index, effectiveAzureMarkup: index ? 0 : 10, azureMarkupPercent: index ? 0 : null, showPrices: !index, ...own, effectiveCurrency: "EUR", effectiveMarket: own.market ?? settings.market, effectiveMarkup: own.markupPercent ?? settings.markupPercent }
})

/** The picture of the guides: five customers with different services, device counts and tags. */
const galleryCustomers = softwareCustomers.map((customer, index) => ({
  ...customer, autopilotPartnerCenterDeviceCount: [16, 8, 23, 26, 12][index] ?? customer.autopilotPartnerCenterDeviceCount,
  allowedModules: index === 1 ? ["autopilot"] : index === 2 ? ["autopilot", "licenses", "costs", "prices"] : customer.allowedModules,
}))

const addedSetup: Setup = { connected: true, customer: true, synced: false, prices: false, backup: false, signIn: false, approved: false, configured: false }

export default function CustomersPreview({ customerId, state, single, discovery }: { discovery?: boolean; customerId?: string; state?: string; single?: boolean }) {
  const [created, setCreated] = useState<CustomerListItem>()
  const [rows] = useState(() => state === "inventory" && !single ? Array.from({ length: 125 }, (_, i) => ({
    ...autopilotCustomers[i % 2], id: `company-${i}`, name: `Company ${String(i).padStart(3, "0")}`,
  })) : state === "empty" ? [] : state === "gallery" ? galleryCustomers : single ? softwareCustomers : autopilotCustomers)
  const [request] = useState(() => createCustomerFixtureRequest(rows, customerUsers, pricing))
  const access = useMemo(() => accessFixture(state ?? "ready", buildClientSecretsFixture(
    state === "missing" || state === "unreadable" ? state : "configured"), created ? [...rows, created] : rows), [created, rows, state])
  // The third page of the long list fails once, to check that the loaded rows stay.
  const failed = useRef(false)
  const send: typeof fetch = async (input, init) => {
    if (String(input).startsWith(signInPath)) return access(input, init)
    if (String(input).endsWith("/end-service")) {
      if (state === "error") return new Response(null, { status: 503 })
      const response = await request(input, init)
      if (!response.ok) return response
      const report: EndServiceReport = await response.json()
      const settings = await access(signInPath)
      const row = settings.ok && ((await settings.json()) as SignInSettings).customers.find(c => c.id === report.customer.id)
      if (row) {
        report.customer.portalSignInEnabled = row.enabled
        report.customer.accessHold = row.paused
        report.people = { approved: row.approved, pending: row.pending }
      } else report.people = null
      if (state === "partial") report.credentials = report.requests = report.confirmations = null
      return Response.json(report)
    }
    if (state === "error" && String(input).startsWith("/api/v1/admin/customers/page?")) return Response.json({}, { status: 503 })
    if (init?.method === "PUT" && state === "stale" && String(input).endsWith("/tags"))
      return Response.json({ message: "The tags changed in the meantime. Check them and save again.", tags: ["Gold", "Someone else"] }, { status: 409 })
    if ((init?.method === "PATCH" || init?.method === "PUT") && (state === "unconfirmed" || state === "stale")) return Response.json({}, { status: state === "stale" ? 409 : 503 })
    if (String(input).startsWith("/api/v1/admin/customers/partner-center")) {
      performance.mark(String(input))
      if (state === "error" || state === "down" || state === "denied") return Response.json({}, { status: state === "denied" ? 403 : 502 })
      const params = new URL(String(input), "http://preview.invalid").searchParams
      if (state === "inventory" && params.get("cursor") === "100" && !failed.current) {
        failed.current = true
        return Response.json({}, { status: 503 })
      }
      if (state === "inventory" && params.get("search") === "expired" && params.has("readAt"))
        return Response.json({ message: "This list has expired. Try again to read it from Partner Center." }, { status: 410 })
      if (state === "loading") await new Promise(resolve => setTimeout(resolve, 3000))
      const duplicateReason = "Another tenant has the same name."
      const items = autopilotCustomers.map(({ name, id, tenantId, status, emailDomain }, index) => ({
        name, tenantId, domain: emailDomain ?? null, customerId: id, status, relationship: "reseller",
        possibleDuplicate: index === 1, duplicateReason: index === 1 ? duplicateReason : null,
      }))
      const other = { customerId: null, status: null, relationship: "advisor" }
      return Response.json(discoveryPage(String(input), state === "empty" ? [] : [...items,
        { ...other, tenantId: "00000000-0000-0000-0000-000000000004", name: "Fabrikam Services", domain: "fabrikam-east.example", possibleDuplicate: true, duplicateReason },
        { ...other, tenantId: "00000000-0000-0000-0000-000000000005", name: "Cedar Logistics", domain: "cedar.example", possibleDuplicate: false, duplicateReason: null },
      ], state === "inventory"))
    }
    return request(input, init)
  }
  const me = { ...buildPreviewMe("admin", "approval_required"), accountMethod: "Signed in as staff" }
  const scope = created ? { customers: [...autopilotCustomers, created], customerId: created.id }
    : single ? { customers: softwareCustomers, customerId } : previewScope(customerId)
  const customer = created ?? scope.customers.find(item => item.id === scope.customerId)
  const users = customer ? customerUsers[customer.id] ?? [] : []
  const people = state === "inventory" && users.length ? Array.from({ length: 1000 }, (_, index) => ({
    ...users[index % users.length], userId: `person-${index}`, displayName: `Person ${index}`, email: `person${index}@example.test`,
  })) : users
  const price = created ? { ...pricing[0], id: created.id, name: created.name } : pricing.find(item => item.id === customer?.id)
  return <PortalShell preview variant="admin" active="customers" me={me} {...scope} customers={(state === "inventory" || state === "gallery") && !single ? rows : scope.customers}>
    {discovery && !created ? <PartnerCenterCustomers preview userId={me.userId} request={send} onAdded={setCreated} />
      : (single || created) && customer ? <CustomerPage key={customer.id} added={!!created && addedNotice({ ...addedSetup, first: { jobsEnabled: true, sync: { state: "queued", customerId: created.id, startedAt: "2026-04-20T18:00:00Z", waitUntil: null } } }, created.id)} preview failPriceSave={state === "price-error" ? "The prices could not be saved. Try again in a few minutes." : undefined} request={send} detail={{ customer: { ...customer, disabledModules: ["licenses"] }, users: people }}
      pricing={state === "no-prices" || !price ? null : { settings, customer: price }}
      schedule={{ jobsEnabled: state !== "jobs-off", nextRunAt: "2026-04-21T02:30:00Z" }} />
      : single ? <p role="status">{customerId ? "This customer is no longer available." : "Choose a customer."}{" "}
        <a href={buildLinks({ variant: "admin", roles: [], preview: true }).customers}>Open Customers</a></p>
      : <AdminCustomersPage userId={me.userId} customerId={scope.customerId} preview request={send} onAdded={setCreated} />}
  </PortalShell>
}
