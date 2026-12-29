import { BillingTabs } from "./AzureUsage"
import { buildConsoleLinks } from "@/lib/navigation"
import { missingLists, month, percent, type AdminLine, type Customer, type Estimate, type Lists } from "@/lib/billing"
import EstimateView from "./EstimateView"
import CreateEstimate from "./CreateEstimate"

type Props = {
  customers: Customer[]; lists: Lists | null
  customer?: Customer; unavailableId?: string; estimate?: Estimate<AdminLine> | null; preview?: boolean
}

/** Estimates only. Markup, customer pricing and price lists are settings. */
export default function AdminBilling({ customers, lists, customer, unavailableId, estimate, preview }: Props) {
  const links = buildConsoleLinks({ variant: "admin", roles: ["Partner.Admin"], customerId: customer?.id, unavailableId, preview })
  const missing = lists && missingLists(lists)
  return <section className="billing-page">
    <div className="billing-heading"><h1 className="page-heading">Billing</h1>
      {customer && <CreateEstimate key={customer.id} customer={customer} preview={preview} />}
    </div>
    <BillingTabs />
    {missing && <div className="notice-banner notice-banner-warning">
      <span>The {month(lists.month)} price list is missing for {missing}. Prices are on request until it is uploaded.</span>
      <a className="summary-link" href={links.priceLists}>Upload price list</a>
    </div>}
    {customer && <p className="autopilot-stats"><span>{customer.effectiveMarket} · {customer.effectiveCurrency}</span><span>License markup {percent(customer.effectiveMarkup)}</span>
      <a className="summary-link" href={links.customer}>Change pricing</a></p>}
    {customer && customer.effectiveMarkup === null && <div className="notice-banner notice-banner-info">
      <span>Selling prices need a default or customer markup.</span>
      <a className="summary-link" href={links.customer}>Set markup</a>
    </div>}
    {customer && estimate ? <EstimateView estimate={estimate} customerId={preview ? undefined : customer.id} admin /> : <div className="empty-panel">{!customers.length
      ? "No customers yet. Add a customer to review estimates and renewals." : customer
        ? "Estimates could not be loaded. Reload the page to try again." : "This customer is unavailable. Choose another customer at the top."}</div>}
  </section>
}
