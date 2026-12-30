import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow, TableWrap } from "@/components/ui/table"
import BilledCostTable from "./BilledCostTable"
import {
  comparable, differenceText, frequencyLabels, historyRows, monthOption, monthStatus, monthsWithData, plural, monthStateText,
  type BilledHistory, type HistoryTotal,
} from "@/lib/billed-history"
import { count } from "@/lib/billing"
import { amount, invoiceHref, monthLabel } from "@/lib/partner-invoices"
import styles from "./PartnerInvoices.module.css"

const failed = <div className="empty-panel" role="alert"><strong>Billed cost could not be loaded</strong>
  <p>Reload this page to try again. If it keeps failing, check the import status above.</p></div>

function Totals({ totals, from, to }: { totals: HistoryTotal[]; from: string; to: string }) {
  // A month with invoices but no line of this kind is Not billed. Only a month without invoices is No data.
  const cell = (value: number | null, lines: number, currency: string) => value == null ? "No data" : lines === 0 ? "Not billed" : amount(value, currency)
  return <section className={styles.totals} aria-label="Total per currency">
    <h3>Total per currency</h3>
    <TableWrap><Table aria-label="Total per currency and billing">
      <TableHeader><TableRow>
        <TableHead scope="col">Billing</TableHead><TableHead scope="col">Currency</TableHead>
        <TableHead scope="col" className="billing-number">{monthLabel(from)}</TableHead><TableHead scope="col" className="billing-number">{monthLabel(to)}</TableHead>
        <TableHead scope="col" className="billing-number">Difference</TableHead>
      </TableRow></TableHeader>
      <TableBody>{totals.map(total => <TableRow key={total.currency + total.frequency}>
        <TableCell>{frequencyLabels[total.frequency]}<small>{plural(total.fromLines, "line")} in {monthLabel(from)}, {count(total.toLines)} in {monthLabel(to)}</small></TableCell>
        <TableCell data-label="Currency">{total.currency}</TableCell>
        <TableCell data-label={monthLabel(from)} className="billing-number">{cell(total.from, total.fromLines, total.currency)}</TableCell>
        <TableCell data-label={monthLabel(to)} className="billing-number">{cell(total.to, total.toLines, total.currency)}</TableCell>
        <TableCell data-label="Difference" className="billing-number">{differenceText(total.difference, total.currency)}</TableCell>
      </TableRow>)}</TableBody>
    </Table></TableWrap>
  </section>
}

/** What Microsoft billed you for one customer in two months, from the invoice lines STYRIMP has stored. */
export default function BilledCostHistory({ customer, history, invalid, kept }: {
  /** The customer the console is scoped to. */
  customer: { id: string; name: string } | null
  history: { data: BilledHistory | null; error: string | null }
  /** The address asked for months that cannot be compared. */
  invalid: boolean
  kept: string
}) {
  const data = history.data
  if (!customer) return <div className="empty-panel"><strong>Choose a customer</strong>
    <p>Billed cost is shown for one customer at a time. Choose a customer in the top bar.</p></div>
  if (!data) return failed
  const { months, from, to } = data
  const withData = monthsWithData(months)
  const picked = [from, to].map(value => months.find(month => month.month === value))
  const ready = from != null && to != null && comparable(data)
  const rows = historyRows(data)
  return <section className={styles.comparison} aria-label={`Billed cost of ${customer.name}`}>
    <div className="billing-heading"><div><h2>Billed cost of {customer.name}</h2>
      <p>What Microsoft billed you for this customer, month by month.</p></div></div>
    <p>These figures come only from the invoice lines STYRIMP has imported and matched to Microsoft&apos;s list. Nothing is estimated and no price list or markup is used.</p>
    {invalid && <p className="notice-banner notice-banner-info" role="status">Choose two different months, the earlier one first. The latest two months with data are shown instead.</p>}
    <form method="get" className="billing-row">
      <input type="hidden" name="tab" value="invoices" /><input type="hidden" name="view" value="history" />
      {[...new URLSearchParams(kept)].map(([name, value]) => <input key={name} type="hidden" name={name} value={value} />)}
      {(["from", "to"] as const).map(name => <label key={name}><span className="field-label">{name === "from" ? "Earlier month" : "Later month"}</span>
        <select className="ui-input" name={name} defaultValue={(name === "from" ? from : to) ?? ""}>
          {(name === "from" ? from : to) == null && <option value="">Choose a month</option>}
          {months.map(month => <option key={month.month} value={month.month}>{monthOption(month)}</option>)}
        </select></label>)}
      <button className="ui-button ui-button-outline ui-button-size-default">Compare months</button>
    </form>
    <details className={styles.coverage}>
      <summary>Verified invoices exist for {count(withData.length)} of {count(months.length)} months</summary>
      <ul>{months.map(month => <li key={month.month}>{monthLabel(month.month)} · {monthStateText[month.state]}
        {month.state !== "none" && <small> · {plural(month.invoices, "invoice")}{month.currencies.length ? `, ${month.currencies.join(" and ")}` : ""}</small>}</li>)}</ul>
    </details>
    {from == null || to == null ? <div className="empty-panel"><strong>Not enough invoices yet</strong>
      <p>Billed cost compares two months that each have a verified invoice. STYRIMP has {plural(withData.length, "such month")}. Turn on the import or import an invoice by number on the Invoices tab.</p></div> : <>
      <ul className={styles.status}>{picked.map(month => month && <li key={month.month}>{monthStatus(month)}</li>)}</ul>
      {!ready ? <div className="empty-panel"><strong>Cannot compare these months</strong>
        <p>A month without a verified invoice has no figures. It is not zero. Choose two months that have data.</p></div>
        : !rows.length ? <div className="empty-panel"><strong>No lines for this customer</strong>
          <p>The invoices of these months have no lines that belong to {customer.name}. If you expected some, check the lines without a customer below.</p></div> : <>
          <Totals totals={data.totals} from={from} to={to} />
          {data.truncated && <p className="notice-banner notice-banner-info" role="status">The {count(rows.length)} products with the largest differences are shown. {count(data.omitted)} more are included in the totals.</p>}
          <BilledCostTable key={`${from}:${to}`} rows={rows} from={from} to={to} kept={kept} />
        </>}
      {data.unassigned.length > 0 && <div className="notice-banner notice-banner-info" role="status">
        <span>{data.unassigned.map(item => `${count(item.lines)} lines in ${monthLabel(item.month)}`).join(" and ")} belong to a tenant that is not a customer in STYRIMP. They are not counted here. They show as Unknown customer in{" "}
          {data.unassigned.flatMap(item => item.numbers).filter((number, index, all) => all.indexOf(number) === index).map((number, index) =>
            <span key={number}>{index > 0 && ", "}<a className="summary-link" href={invoiceHref(number, "lines", {}, kept)}>{number}</a></span>)}.</span></div>}
    </>}
    <p className="billing-note">The month is the month in which Microsoft issued the invoice, as in Unusual costs. Amounts are before tax and only from verified invoices. A month with no verified invoice is No data, never zero. A month may have more than one invoice, and only imported invoices count.</p>
    <p className="billing-note">Credits (negative lines and lines with a credit reason) and mid-term changes such as added or removed seats, which Microsoft prorates, are part of the amount. Open a product to see them apart. The quantity counts regular charges only.</p>
    <p className="billing-note">Currencies are never added or compared. Yearly and three-year charges billed in full are listed as Billed once and compared only with the same kind of charge.</p>
  </section>
}
