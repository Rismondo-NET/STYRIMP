"use client"

import { useEffect, useMemo, useRef, useSyncExternalStore } from "react"
import { useInfiniteQuery } from "@tanstack/react-query"
import { Button } from "@/components/ui/button"
import { InventoryBody } from "@/components/inventory/InventoryBody"
import { Table, TableWrap } from "@/components/ui/table"
import { count, date, request } from "@/lib/billing"
import {
  amount, apiFilters, chargeLabel, chargeOptions, chargeWord, customerName, invoiceHref, noSubscription, price, quantity,
  type InvoiceLine, type InvoicePage, type LineFilters, type Names,
} from "@/lib/partner-invoices"
import styles from "./PartnerInvoices.module.css"

const pageSize = 50
const never = () => () => {}
const period = ({ chargeStart, chargeEnd }: InvoiceLine) =>
  chargeStart && chargeEnd ? `${date(chargeStart)} – ${date(chargeEnd)}` : chargeStart || chargeEnd ? date((chargeStart || chargeEnd)!) : "—"

function LineRow({ line, index, currency, names }: { line: InvoiceLine; index: number; currency: string; names: Names }) {
  const credit = line.subtotal < 0 || line.creditReason
  const word = chargeWord(line.chargeType)
  return <tr aria-rowindex={index + 2}>
    <td>{customerName(names, line.customerId, line.tenantId)}<small>{line.subscriptionId || noSubscription}</small></td>
    <td data-label="Product">{line.productName || line.productId || "—"}<small>{line.skuName || line.skuId}</small></td>
    <td data-label="Charge type">{chargeLabel(line.chargeType)}
      {word && <small>{word}</small>}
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

/**
 * Lines of one invoice. The first 50 come with the page, the next 50 load near the bottom.
 * A filter is a form that opens the page again, so the list never mixes two filters.
 */
export default function PartnerInvoiceLines({ data, filters, names, directory, kept, hidden, fixture }: {
  data: InvoicePage; filters: LineFilters; names: Names
  /** Customers to choose from, when the list could be read. */
  directory: { id: string; name: string }[]
  kept: string; hidden: [string, string][]
  /** All matching lines, for the preview that has no API. */
  fixture?: { lines: InvoiceLine[]; retry?: boolean; replaced?: boolean }
}) {
  const { invoice } = data
  const filtered = Boolean(filters.customer || filters.tenant || filters.subscription || filters.chargeType)
  const end = useRef<HTMLDivElement>(null)
  // Known only in the browser, so the server and the first render agree and show no button.
  const observed = useSyncExternalStore(never, () => typeof IntersectionObserver !== "undefined", () => null)
  const failOnce = useRef(fixture?.retry)
  const list = useInfiniteQuery({
    queryKey: ["partner-invoice-lines", invoice.invoiceNumber, invoice.importedAt, apiFilters(filters).toString(), Boolean(fixture)],
    initialPageParam: 1, initialData: { pages: [data], pageParams: [1] },
    retry: false, staleTime: Infinity, refetchOnWindowFocus: false, refetchOnReconnect: false, refetchOnMount: false, gcTime: 0,
    queryFn: async ({ pageParam, signal }): Promise<InvoicePage> => {
      if (failOnce.current) {
        failOnce.current = false
        throw new Error("Preview page unavailable")
      }
      const page = fixture
        ? { ...data, page: pageParam, invoice: fixture.replaced ? { ...invoice, importedAt: "2027-01-01T10:00:00Z" } : invoice,
            lines: fixture.lines.slice((pageParam - 1) * pageSize, pageParam * pageSize) }
        : await request<InvoicePage>(`/partner-invoices/${encodeURIComponent(invoice.invoiceNumber)}?${apiFilters(filters, pageParam)}`, undefined, signal)
      if (page.invoice.importedAt !== invoice.importedAt) {
        // Refresh the server-rendered heading and first page together, retaining the address and filters.
        if (!signal.aborted) window.location.reload()
        throw new Error("Invoice replaced")
      }
      return page
    },
    getNextPageParam: (last, pages) => last.lines.length > 0 && pages.reduce((sum, page) => sum + page.lines.length, 0) < last.total ? pages.length + 1 : undefined,
  })
  const { hasNextPage, fetchNextPage, isFetchingNextPage, isFetchNextPageError } = list
  const lines = useMemo(() => list.data.pages.flatMap(page =>
    page.lines.map(line => ({ id: String(line.lineNumber), line }))), [list.data.pages])
  const total = list.data.pages.at(-1)!.total
  useEffect(() => {
    if (observed !== true || !end.current || !hasNextPage || isFetchingNextPage || isFetchNextPageError) return
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) {
        observer.disconnect()
        void fetchNextPage()
      }
    }, { rootMargin: "400px" })
    observer.observe(end.current)
    return () => observer.disconnect()
  }, [observed, hasNextPage, fetchNextPage, isFetchingNextPage, isFetchNextPageError, lines.length])

  return <section className={styles.lines} aria-label="Invoice lines">
    <form method="get" className={`billing-row ${styles.filters}`}>
      {hidden.map(([name, value]) => <input key={name} type="hidden" name={name} value={value} />)}
      {directory.length > 0 && <label><span className="field-label">Customer</span>
        <select className="ui-input" name="customer" defaultValue={filters.customer ?? ""}>
          <option value="">All customers</option>
          {directory.map(customer => <option key={customer.id} value={customer.id}>{customer.name}</option>)}
        </select>
      </label>}
      <label><span className="field-label">Charge type</span>
        <select className="ui-input" name="chargeType" defaultValue={filters.chargeType ?? ""}>
          <option value="">All charges</option>
          {chargeOptions(lines.map(({ line }) => line.chargeType), filters.chargeType).map(option =>
            <option key={option.value} value={option.value}>{option.label}</option>)}
        </select>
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
    {lines.length ? <TableWrap><Table aria-label={`Lines of invoice ${invoice.invoiceNumber}`} aria-rowcount={total + 1}>
      <thead><tr aria-rowindex={1}><th>Customer</th><th>Product</th><th>Charge type</th><th>Charge period</th><th className="billing-number">Quantity</th>
        <th className="billing-number">Unit price</th><th className="billing-number">Subtotal</th><th className="billing-number">Tax</th><th className="billing-number">Total</th></tr></thead>
      <InventoryBody rows={lines} bounded={lines.length > pageSize} height={86} span={9}>
        {({ id, line }, index) => <LineRow key={id} line={line} index={index} currency={invoice.currency} names={names} />}
      </InventoryBody>
    </Table></TableWrap> : <div className="empty-panel">
      <strong>{filtered ? "No lines match these filters" : "This invoice has no lines"}</strong>
      <p>{filtered ? "Clear the filters to see every line." : "Import the invoice again with Check now."}</p>
    </div>}
    <div ref={end} role="status" className={styles.more}>
      {total > 0 && <>{count(lines.length)} of {count(total)} {filtered ? "matching " : ""}lines loaded. </>}
      {isFetchingNextPage ? "Loading more lines..." : !hasNextPage && lines.length > 0 && !isFetchNextPageError ? "End of lines." : null}
    </div>
    {isFetchNextPageError && <div role="alert" className={styles.retry}>The next lines could not be loaded.{" "}
      <Button variant="outline" onClick={() => void fetchNextPage()}>Retry loading lines</Button></div>}
    {observed === false && hasNextPage && !isFetchNextPageError && <Button variant="outline" disabled={isFetchingNextPage} onClick={() => void fetchNextPage()}>
      Load {count(Math.min(pageSize, total - lines.length))} more lines</Button>}
    <p className="billing-note">Amounts are in {invoice.currency}, the currency of this invoice. A unit price is in the pricing currency of its line.</p>
  </section>
}
