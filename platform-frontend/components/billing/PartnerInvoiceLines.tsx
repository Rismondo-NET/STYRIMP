import { Input } from "@/components/ui/input"
import { Table, TableWrap } from "@/components/ui/table"
import { count, date } from "@/lib/billing"
import {
  amount, customerName, invoiceHref, noSubscription, price, quantity, type InvoiceLine, type InvoicePage, type LineFilters, type Names,
} from "@/lib/partner-invoices"
import styles from "./PartnerInvoices.module.css"

const pageSize = 50
const period = ({ chargeStart, chargeEnd }: InvoiceLine) =>
  chargeStart && chargeEnd ? `${date(chargeStart)} – ${date(chargeEnd)}` : chargeStart || chargeEnd ? date((chargeStart || chargeEnd)!) : "—"

function LineRow({ line, currency, names }: { line: InvoiceLine; currency: string; names: Names }) {
  const credit = line.subtotal < 0 || line.creditReason
  return <tr>
    <td>{customerName(names, line.customerId, line.tenantId)}<small>{line.subscriptionId || noSubscription}</small></td>
    <td data-label="Product">{line.productName || line.productId || "—"}<small>{line.skuName || line.skuId}</small></td>
    <td data-label="Charge type">{line.chargeType}
      <small>Line {count(line.lineNumber)}</small>
      {line.creditReason && <small>{line.creditReason}</small>}
      {line.adjustment && <small>Adjusted</small>}
      {credit && !line.creditReason && <small>Credit</small>}</td>
    <td data-label="Charge period">{period(line)}</td>
    <td data-label="Quantity" className="billing-number">{quantity(line.billableQuantity ?? line.quantity)}</td>
    <td data-label="Unit price" className="billing-number">{price(line.effectiveUnitPrice, line.pricingCurrency || currency)}
      {line.pricingCurrency && line.pricingCurrency !== currency && <small>Billed in {currency}</small>}</td>
    <td data-label="Subtotal" className="billing-number">{amount(line.subtotal, currency)}</td>
    <td data-label="Tax" className="billing-number">{amount(line.tax, currency)}</td>
    <td data-label="Total" className="billing-number">{amount(line.total, currency)}</td>
  </tr>
}

/** Lines of one invoice, 50 to a page. Filtering and paging are links and a form, so they work with the keyboard and without scripts. */
export default function PartnerInvoiceLines({ data, filters, names, directory, kept, hidden }: {
  data: InvoicePage; filters: LineFilters; names: Names
  /** Customers to choose from, when the list could be read. */
  directory: { id: string; name: string }[]
  kept: string; hidden: [string, string][]
}) {
  const { invoice, page, total, lines } = data
  const pages = Math.max(1, Math.ceil(total / pageSize))
  const filtered = Boolean(filters.customer || filters.tenant || filters.subscription || filters.chargeType)
  const known = [...new Set(lines.map(line => line.chargeType))]
  const link = (target: number) => invoiceHref(invoice.invoiceNumber, "lines", { ...filters, page: target }, kept)
  const first = (page - 1) * pageSize + 1
  return <section className={styles.lines} aria-label="Invoice lines">
    <form method="get" className={`billing-row ${styles.filters}`}>
      {hidden.map(([name, value]) => <input key={name} type="hidden" name={name} value={value} />)}
      {directory.length > 0 && <label><span className="field-label">Customer</span>
        <select className="ui-input" name="customer" defaultValue={filters.customer ?? ""}>
          <option value="">All customers</option>
          {directory.map(customer => <option key={customer.id} value={customer.id}>{customer.name}</option>)}
        </select>
      </label>}
      <label><span className="field-label">Charge type (exact)</span>
        <Input name="chargeType" list="charge-types" defaultValue={filters.chargeType ?? ""} autoComplete="off" spellCheck={false} />
        <datalist id="charge-types">{known.map(type => <option key={type} value={type} />)}</datalist>
      </label>
      {filters.tenant && <input type="hidden" name="tenant" value={filters.tenant} />}
      {filters.subscription && <input type="hidden" name="subscription" value={filters.subscription} />}
      <button className="ui-button ui-button-outline ui-button-size-default">Filter lines</button>
      {filtered && <a className="ui-button ui-button-ghost ui-button-size-default" href={invoiceHref(invoice.invoiceNumber, "lines", {}, kept)}>Clear filters</a>}
    </form>
    {(filters.tenant || filters.subscription) && <p className="billing-note">
      {filters.tenant && <>Customer {customerName(names, undefined, filters.tenant)}. </>}
      {filters.subscription && <>Subscription {filters.subscription}.</>}
    </p>}
    <p role="status" className={styles.count}>
      {total ? `${count(first)}–${count(first + lines.length - 1)} of ${count(total)} ${filtered ? "matching " : ""}lines · Page ${count(page)} of ${count(pages)}`
        : "0 lines"}
    </p>
    {lines.length ? <TableWrap><Table aria-label={`Lines of invoice ${invoice.invoiceNumber}`}>
      <thead><tr><th>Customer</th><th>Product</th><th>Charge type</th><th>Charge period</th><th className="billing-number">Quantity</th>
        <th className="billing-number">Unit price</th><th className="billing-number">Subtotal</th><th className="billing-number">Tax</th><th className="billing-number">Total</th></tr></thead>
      <tbody>{lines.map(line => <LineRow key={line.lineNumber} line={line} currency={invoice.currency} names={names} />)}</tbody>
    </Table></TableWrap> : <div className="empty-panel">
      <strong>{filtered ? "No lines match these filters" : "This invoice has no lines"}</strong>
      <p>{filtered ? "Clear the filters to see every line. A charge type must match exactly." : "Import the invoice again with Check now."}</p>
    </div>}
    {pages > 1 && <nav className={styles.pager} aria-label="Pages">
      {page > 1 ? <a className="ui-button ui-button-outline ui-button-size-default" rel="prev" href={link(page - 1)}>Previous page</a>
        : <span className="ui-button ui-button-outline ui-button-size-default" aria-disabled="true">Previous page</span>}
      {page < pages ? <a className="ui-button ui-button-outline ui-button-size-default" rel="next" href={link(page + 1)}>Next page</a>
        : <span className="ui-button ui-button-outline ui-button-size-default" aria-disabled="true">Next page</span>}
    </nav>}
    <p className="billing-note">Amounts are in {invoice.currency}, the currency of this invoice. A unit price is in the pricing currency of its line.</p>
  </section>
}
