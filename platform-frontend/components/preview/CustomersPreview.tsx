"use client"

import { useState } from "react"
import AdminCustomersPage from "@/components/AdminCustomersPage"
import PartnerCenterCustomers from "@/components/PartnerCenterCustomers"
import CustomerPage from "@/components/CustomerPage"
import PortalShell from "@/components/PortalShell"
import type { Customer, Settings } from "@/lib/billing"
import { buildPreviewMe } from "@/components/licenses/preview-fixtures"
import { createCustomerFixtureRequest } from "./customer-request"
import { autopilotCustomers, customerUsers, previewScope, softwareCustomers } from "./fixtures"

const settings: Settings = { market: "AT", currency: "EUR", markupPercent: 12.5, azureMarkupPercent: 10, month: "2026-12-01", countries: { AT: "Austria", DE: "Germany", FR: "France" } }
const pricing: Customer[] = softwareCustomers.map(({ id, name }, index) => {
  const own = index ? { market: "DE", markupPercent: 0 } : { market: null, markupPercent: null }
  return { id, name, enabled: !index, azureEnabled: !index, effectiveAzureMarkup: index ? 0 : 10, azureMarkupPercent: index ? 0 : null, showPrices: !index, ...own, effectiveCurrency: "EUR", effectiveMarket: own.market ?? settings.market, effectiveMarkup: own.markupPercent ?? settings.markupPercent }
})

export default function CustomersPreview({ customerId, state, single, discovery }: { discovery?: boolean; customerId?: string; state?: string; single?: boolean }) {
  const [request] = useState(() => createCustomerFixtureRequest(single ? softwareCustomers : autopilotCustomers, customerUsers))
  const send: typeof fetch = (input, init) => state === "unconfirmed" && init?.method === "PATCH"
    ? Promise.resolve(Response.json({}, { status: 503 })) : request(input, init)
  const me = buildPreviewMe("admin", "approval_required")
  const scope = single ? { customers: softwareCustomers, customerId: customerId ?? softwareCustomers[0].id } : previewScope(customerId)
  const customer = scope.customers.find((item) => item.id === scope.customerId)
  return <PortalShell preview variant="admin" active="customers" me={me} {...scope}>
    {discovery ? <PartnerCenterCustomers preview userId={me.userId} request={async () => {
      if (state === "error") return Response.json({}, { status: 502 })
      const duplicateReason = "Another tenant has the same name."
      const items = autopilotCustomers.map(({ name, id, tenantId, status, emailDomain }, index) => ({
        name, tenantId, domain: emailDomain, customerId: id, status, relationship: "reseller",
        possibleDuplicate: index === 1, duplicateReason: index === 1 ? duplicateReason : null,
      }))
      const other = { customerId: null, status: null, relationship: "advisor" }
      return Response.json({ readAt: "2026-04-21T02:30:00Z", items: state === "empty" ? [] : [...items,
        { ...other, tenantId: "00000000-0000-0000-0000-000000000004", name: "Fabrikam Services", domain: "fabrikam-east.example", possibleDuplicate: true, duplicateReason },
        { ...other, tenantId: "00000000-0000-0000-0000-000000000005", name: "Cedar Logistics", domain: "cedar.example", possibleDuplicate: false, duplicateReason: null },
      ] })
    }} /> : single && customer ? <CustomerPage key={customer.id} preview request={request} detail={{ customer: { ...customer, disabledModules: ["licenses"] }, users: customerUsers[customer.id] ?? [] }}
      pricing={state === "no-prices" ? null : { settings, customer: pricing.find((item) => item.id === customer.id)! }}
      schedule={{ jobsEnabled: state !== "jobs-off", nextRunAt: "2026-04-21T02:30:00Z" }} />
      : <AdminCustomersPage userId={me.userId} customerId={scope.customerId} preview request={send} customers={state === "empty" || state === "error" ? [] : autopilotCustomers} customersUnavailable={state === "error"} pricing={pricing} />}
  </PortalShell>
}
