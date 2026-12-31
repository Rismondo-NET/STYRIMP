import Quotations from "./Quotations"
import { sampleQuotations } from "../preview/quotations"
import AccountingInvoices, { type Account } from "./AccountingInvoices"
import AzureCosts from "../azure/AzureCosts"
import AzureUsage, { BillingTabs } from "./AzureUsage"
import PartnerInvoicesPage from "./PartnerInvoicesPage"
import type { InvoiceQuery } from "@/lib/partner-invoices"
import { previewView } from "../preview/partner-invoices"
import { syncDemo, usageDemo } from "../preview/azure-costs"
import { notFound } from "next/navigation"
import { autopilotCustomers, previewScope } from "@/components/preview/fixtures"
import { selectCustomer } from "@/lib/customer-selection"
import PortalShell from "@/components/PortalShell"
import RecurringSalesPage from "./RecurringSalesPage"
import { sampleSales } from "../preview/recurring-sales"
import AdminBilling from "./AdminBilling"
import EstimateView from "./EstimateView"
import { CustomerPricing, PriceLists } from "./PricingSettings"
import RegionSettings from "./RegionSettings"
import type { Change } from "@/lib/price-list-changes"
import type { Customer, Line, Lists, Settings } from "@/lib/billing"

export type PreviewQuery = Omit<InvoiceQuery, "customerId"> & { subscriptionId?: string; state?: string; customerId?: string }

export default function BillingPreview({ area, query }: { area: "admin" | "customer" | "region" | "pricing" | "price-lists"; query: PreviewQuery }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const empty = query.state === "empty"
  const asOf = "2026-12-27T09:00:00Z"
  const month = "2026-12-01"
  const settings: Settings = { market: "AT", currency: "EUR", azureMarkupPercent: 10, markupPercent: empty ? null : 12.5, month,
    countries: { AT: "Austria", DE: "Germany", FR: "France", DK: "Denmark" } }
  const noInventory = empty || query.state === "unsynced"
  const lines: Line[] = noInventory ? [] : [
    { id: "s1", name: "Fictional Nimbus Suite", billingCycle: "MONTHLY", quantity: 24, unitPrice: 11.25, total: 270, currency: "EUR", autoRenew: true, termEnd: "2027-01-15T10:00:00Z" },
    { id: "s2", name: "Fictional Finch Studio", billingCycle: "ANNUAL", quantity: 6, unitPrice: 135, total: 810, currency: "EUR", autoRenew: true, termEnd: "2027-03-02T10:00:00Z" },
    { id: "s3", name: "Fictional Cirrus Archive", billingCycle: "MONTHLY", quantity: 2, unitPrice: null, total: null, currency: "EUR", autoRenew: false, termEnd: "2027-04-04T10:00:00Z" },
  ]
  const estimate = { asOf, listMonth: empty ? null : month, subscriptions: lines,
    subscriptionsReadAt: query.state === "unsynced" ? null : "2026-12-27T02:30:00Z",
    lastSyncStatus: query.state === "failed" ? "failed" : query.state === "unsynced" ? null : "success",
    totals: noInventory ? [] : [{ currency: "EUR", billingCycle: "MONTHLY", amount: 270 }, { currency: "EUR", billingCycle: "ANNUAL", amount: 810 }] }
  const me = { displayName: "Robin Example", customer: { name: "Contoso Manufacturing" }, roles: [area === "customer" ? "Customer.BillingReader" : "Partner.Admin"] }
  const usage = usageDemo(query.month ?? null, area === "admin", empty, query.state === "stale", query.subscriptionId, query.customerId === autopilotCustomers[1].id ? 0 : 10, query.state)
  const access = { licenseBilling: true, azureBilling: true, invoices: query.state !== "module-off" }
  if (area === "customer") return <PortalShell preview variant="customer" active="billing" me={me} billingEnabled>
    {query.tab === "customer-invoices" && access.invoices ? <AccountingInvoices access={access} customerId="demo" preview={sampleAccount(query.state)} /> :
      query.tab === "azure" ? <AzureCosts data={usage} admin={false} preview access={access} /> :
      <section className="billing-page"><h1 className="page-heading">Billing</h1><BillingTabs admin={false} access={access} /><EstimateView estimate={estimate} /></section>}
  </PortalShell>
  if (area === "region") return <PortalShell preview variant="admin" active="settings" me={me} {...previewScope(query.customerId)}>
    <RegionSettings settings={settings} preview={{ customers: empty ? 0 : 1, products: empty ? 0 : 437 }} />
  </PortalShell>
  const customers: Customer[] = empty ? [] : [
    { id: autopilotCustomers[0].id, name: autopilotCustomers[0].name, market: null, markupPercent: null, enabled: true, showPrices: true, effectiveMarket: "AT", effectiveCurrency: "EUR", effectiveMarkup: 12.5, effectiveAzureMarkup: 10, azureEnabled: true },
    { id: autopilotCustomers[1].id, name: autopilotCustomers[1].name, market: "DE", markupPercent: 0, enabled: false, showPrices: false, effectiveMarket: "DE", effectiveCurrency: "EUR", effectiveMarkup: 0, effectiveAzureMarkup: 0, azureMarkupPercent: 0, azureEnabled: false },
  ]
  const customer = selectCustomer(customers, query.customerId).customer ?? undefined
  const uploads = empty ? [] : ["AT", "DE"].map(market => ({ id: market, fileName: `Fictional-${market}-202612.csv`, uploadedAt: "2026-12-23T12:15:00Z", market, month, rowCount: 123450, status: "completed", active: true, userErrorReason: null }))
  const lists: Lists = { month, asOf, uploads, countries: empty ? [{ market: "AT", list: null, available: [], needed: ["EUR"], current: false }] :
    uploads.map(list => ({ market: list.market, list, available: ["CHF", "DKK", "EUR", "GBP", "NOK", "SEK"], needed: ["EUR"], current: true })) }
  if (uploads.length) lists.uploads.push(
    { ...uploads[0], id: "november", month: "2026-11-01", fileName: "Fictional-AT-202611.csv", uploadedAt: "2026-11-01T10:00:00Z" },
    { ...uploads[0], id: "previous", active: false, fileName: "Previous.csv", uploadedAt: "2026-12-10T09:00:00Z" },
    { ...uploads[0], id: "review", active: false, fileName: "Reduced.csv", rowCount: 40000, userErrorReason: "This list has fewer than half the rows. Missing currencies include GBP." },
  )
  const changes = Array.from({ length: 56 }, (_, i): Change => {
    const kind = (["repriced", "added", "removed", "ambiguous"] as const)[i % 4]
    const oldCost = kind === "added" ? null : 100
    const newCost = kind === "removed" || kind === "ambiguous" ? null : i % 8 ? 95 : 112
    const difference = oldCost && newCost ? newCost - oldCost : null
    return {
      offer: { productId: `FICT-${String(i + 1).padStart(3, "0")}`, skuId: "1", termDuration: "P1Y", billingPlan: "MONTHLY",
        segment: "Commercial", currency: "EUR", tierMin: 1, tierMax: 49 },
      kind, productTitle: ["Fictional Nimbus", "Fictional Finch", "Fictional Cirrus"][i % 3], skuTitle: `Studio ${i + 1}`,
      oldCost, newCost, difference, percent: difference, oldErp: oldCost ? 130 : null, newErp: newCost ? 135 : null,
    }
  })
  if (area === "pricing" || area === "price-lists") return <PortalShell preview variant="admin" active="settings" me={me} {...previewScope(query.customerId)}>
    {area === "pricing" ? <CustomerPricing preview settings={settings} customers={customers} /> : <PriceLists preview changes={changes} settings={settings} lists={lists} />}
  </PortalShell>
  const adminEstimate = { ...estimate, subscriptions: lines.map((subscription, i) => ({ subscription, daysToRenewal: [19, 65, null][i],
    pricing: i === 2 ? null : { cost: i ? 120 : 10, markupPercent: 12.5, erpPrice: i ? 130 : 13, aboveErp: i === 1 } })) }
  return <PortalShell preview variant="admin" active="billing" me={me} customers={empty ? [] : autopilotCustomers} customerId={customer?.id} unavailableId={customer ? undefined : query.customerId}>
    {query.tab === "recurring-sales" ? <RecurringSalesPage report={sampleSales(customers, query.state)} /> :
      query.tab === "quotations" ? <Quotations staff customerId={customer?.id ?? "demo"} name={customer?.name ?? "Contoso Manufacturing"} preview={sampleQuotations(true).map(q => query.state === "repriced" ? { ...q, currency: "CHF" } : q)} /> :
      query.tab === "customer-invoices" ? <AccountingInvoices admin customerId={customer?.id ?? "demo"} preview={sampleAccount(query.state)} /> :
      query.tab === "invoices" ? <PartnerInvoicesPage {...previewView(query)} /> :
      query.tab === "azure" ? <AzureCosts admin preview customerId={customer?.id} data={{ ...usage, portalVisible: customer?.azureEnabled }} /> :
      query.tab === "usage" ? <AzureUsage preview initial={syncDemo(query.state)} /> : <AdminBilling preview lists={lists} hasCustomers={customers.length > 0} customer={customer} unavailableId={customer ? undefined : query.customerId} estimate={customer?.id === autopilotCustomers[1].id ? { ...adminEstimate, totals: [], subscriptions: [] } : adminEstimate} />}
  </PortalShell>
}

function sampleAccount(state?: string): Account {
  const lastGoodRead = "2026-12-27T09:00:00Z"
  if (state === "unreadable") return { state, lastGoodRead, message: "Invoices cannot be read at the moment. Try again later." }
  if (state === "disabled") return { state, lastGoodRead: null, message: "Accounting is turned off. Contact your administrator." }
  if (state === "unlinked") return { state, lastGoodRead: null, message: "No accounting number is linked. Contact your administrator." }
  const common = { version: "2", kind: "Invoice" as const, date: "2026-12-01", due: "2026-12-15", currency: "EUR", disputed: false,
    hasDocument: true, timing: "NotApplicable", total: "110.00", open: "0.00" }
  if (state === "empty") return { state: "ready", revision: 1, lastGoodRead, invoices: [], balances: { EUR: "0.00" } }
  return { state: "ready", revision: 1, lastGoodRead, balances: { EUR: "35.25", USD: "-12.50" }, invoices: [
    { ...common, id: "one", number: "INV-120", payment: "PartPaid", disputed: true, timing: "Overdue", open: "35.25" },
    { ...common, id: "two", number: "CN-048", payment: "CreditNote", kind: "CreditNote", currency: "USD", total: "-12.50", open: "-12.50" },
    { ...common, id: "three", number: "INV-118", payment: "Paid" },
    { ...common, id: "four", number: "INV-117", payment: "Cancelled", hasDocument: false },
  ] }
}
