"use client"

import { useState } from "react"
import AdminCustomersPage from "@/components/AdminCustomersPage"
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

export default function CustomersPreview({ customerId, state, single }: { customerId?: string; state?: string; single?: boolean }) {
  const [request] = useState(() => createCustomerFixtureRequest(single ? softwareCustomers : autopilotCustomers, customerUsers))
  const send: typeof fetch = (input, init) => state === "unconfirmed" && init?.method === "PATCH"
    ? Promise.resolve(Response.json({}, { status: 503 })) : request(input, init)
  const me = buildPreviewMe("admin", "approval_required")
  const scope = single ? { customers: softwareCustomers, customerId: customerId ?? softwareCustomers[0].id } : previewScope(customerId)
  const customer = scope.customers.find((item) => item.id === scope.customerId)
  return <PortalShell preview variant="admin" active="customers" me={me} {...scope}>
    {single && customer ? <CustomerPage key={customer.id} preview request={request} detail={{ customer: { ...customer, disabledModules: ["licenses"] }, users: customerUsers[customer.id] ?? [] }}
      pricing={state === "no-prices" ? null : { settings, customer: pricing.find((item) => item.id === customer.id)! }}
      schedule={{ jobsEnabled: state !== "jobs-off", nextRunAt: "2026-04-21T02:30:00Z" }} />
      : <AdminCustomersPage userId={me.userId} customerId={scope.customerId} preview request={send} customers={state === "empty" || state === "error" ? [] : autopilotCustomers} customersUnavailable={state === "error"} pricing={pricing} />}
  </PortalShell>
}
