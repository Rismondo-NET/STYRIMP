import { FileX } from "lucide-react"
import { Badge } from "@/components/ui/badge"
import { BillingTabs } from "./AzureUsage"
import BilledCostHistory from "./BilledCostHistory"
import PartnerInvoiceComparison from "./PartnerInvoiceComparison"
import PartnerInvoiceLines from "./PartnerInvoiceLines"
import PartnerInvoiceList, { ResultBadge } from "./PartnerInvoiceList"
import PartnerInvoiceSetup from "./PartnerInvoiceSetup"
import UnusualCosts from "./UnusualCosts"
import { count, date, money } from "@/lib/billing"
import type { BilledHistory } from "@/lib/billed-history"
import {
  apiFilters, changeRows, checkRows, compareAdvice, comparisonCounts, csvPath, exact, exactSigned, extraCopyNote, invoiceHref, invoiceState, keptNote, mismatchOf, storedNote, monthLabel, nameIndex, tabHref,
  type Invoice, type InvoiceLine, type InvoicePage, type InvoiceSync, type LineFilters, type Reconciliation, type UnusualReport,
} from "@/lib/partner-invoices"
import styles from "./PartnerInvoices.module.css"

type Loaded<T> = { data: T | null; error: string | null }
export type PartnerInvoiceView = {
  sync: InvoiceSync | null
  invoices: Loaded<Invoice[]>
  directory: { id: string; name: string; tenantId: string }[]
  /** The customer the console is scoped to, as a query string. */
  kept: string
  preview?: boolean
  /** Fixture comparisons by invoice number. Only the preview has them. */
  comparisons?: Record<string, Reconciliation>
} & ({ view: "invoices" } | { view: "history"; customer: { id: string; name: string } | null; invalid: boolean; history: Loaded<BilledHistory> }
  | { view: "unusual"; months: string[]; month: string | null; unusual: Loaded<UnusualReport> }
  | { view: "invoice"; number: string; part: "lines" | "comparison"; filters: LineFilters; page: Loaded<InvoicePage>; comparison: Loaded<Reconciliation> | null; fixture?: { lines: InvoiceLine[]; retry?: boolean; replaced?: boolean } }
)
export type { InvoiceLine }

const tab = (label: string, href: string, current: boolean) => <a href={href} aria-current={current ? "page" : undefined}>{label}</a>
const failed = (what: string) => <div className="empty-panel" role="alert">
  <strong>{what} could not be loaded</strong><p>Reload this page to try again. If it keeps failing, check the import status above.</p></div>

function Heading({ number, invoice, csv }: { number: string; invoice: Invoice | null; csv: string | undefined }) {
  return <div className="billing-heading">
    <div>
      <h2>Invoice {number}</h2>
      {invoice && <p>Issued {date(invoice.invoiceDate)} · Total {money(invoice.total, invoice.currency)} · {count(invoice.lineCount)} lines ·{" "}
        <Badge variant={invoice.complete && !invoice.copyOf ? "success" : "neutral"}>{invoiceState(invoice)}</Badge></p>}
    </div>
    {csv && <a className="ui-button ui-button-default ui-button-size-default" href={csv} download>Export CSV</a>}
  </div>
}

function Invoices({ props, kept }: { props: PartnerInvoiceView & { view: "invoice" }; kept: string }) {
  const { number, part, filters, page, comparison } = props
  const invoice = page.data?.invoice ?? null
  const names = nameIndex(props.directory)
  const csv = !invoice ? undefined : csvPath(number, part === "lines" ? filters : {})
  const mismatch = invoice && mismatchOf(invoice)
  return <>
    <a className="summary-link" href={tabHref(kept)}>All Microsoft invoices</a>
    <Heading number={number} invoice={invoice} csv={csv} />
    {!page.data ? failed("This invoice") : <>
      {invoice!.copyOf ? <p className="notice-banner notice-banner-info">{extraCopyNote(invoice!.copyOf)}{" "}
        <a className="summary-link" href={invoiceHref(invoice!.copyOf, "lines", {}, kept)}>Open invoice {invoice!.copyOf}</a></p>
        : mismatch ? <p className="notice-banner notice-banner-info">Not verified. {mismatch.wasVerified ? keptNote + " " : storedNote + " "}
        {mismatch.listedAmount != null && `Microsoft ${mismatch.wasVerified ? "now " : ""}lists ${exact(mismatch.listedAmount, invoice!.currency)}. `}
        {mismatch.sumLabel}: {exact(mismatch.lineSum, invoice!.currency)}.{" "}
        {mismatch.difference != null && `Difference: ${exactSigned(mismatch.difference, invoice!.currency)}. `}{compareAdvice}</p>
        : !invoice!.complete && <p className="notice-banner notice-banner-info">This invoice has not been matched to Microsoft&apos;s list yet. Its lines are shown as imported, and the comparison cannot rely on them.</p>}
      <nav className="autopilot-workspace-tabs link-tabs" aria-label="Invoice">
        {tab("Lines", invoiceHref(number, "lines", {}, kept), part === "lines")}
        {tab("Comparison", invoiceHref(number, "comparison", {}, kept), part === "comparison")}
      </nav>
      {part === "lines" ? <PartnerInvoiceLines key={number + apiFilters(filters)} data={page.data} filters={filters} fixture={props.fixture} names={names} kept={kept} directory={props.directory}
        hidden={[...new URLSearchParams(kept)].concat([["tab", "invoices"], ["invoice", number]])} />
        : !comparison?.data ? failed("The comparison") : <Comparison number={number} report={comparison.data} names={names} kept={kept} />}
    </>}
  </>
}

function Comparison({ number, report, names, kept }: { number: string; report: Reconciliation; names: ReturnType<typeof nameIndex>; kept: string }) {
  const counts = comparisonCounts(report)
  return <section className={styles.comparison} aria-label="Comparison with STYRIMP's figures">
    <p>STYRIMP compares what Microsoft billed with the amounts it expects from the seats and price lists it has. It can only check a charge when it has the evidence for it.</p>
    <p className={styles.result}><ResultBadge result={report.result} /><span>{report.reason}</span></p>
    <p className="billing-note">{count(counts.match)} match · {count(counts.difference)} differ · {count(counts.cannotCheck)} cannot be checked · amounts before tax in {report.currency}</p>
    {report.customers.length ? <PartnerInvoiceComparison number={number} rows={checkRows(report, names)} kept={kept} />
      : <div className="empty-panel"><strong>Nothing to compare</strong><p>This invoice has no lines that belong to a subscription yet. Import it again with Check now.</p></div>}
  </section>
}

function Unusual({ props, kept }: { props: PartnerInvoiceView & { view: "unusual" }; kept: string }) {
  const { months, month, unusual } = props
  if (props.invoices.error) return failed("Invoices")
  if (!months.length) return <div className="empty-panel"><strong>No closed month to look at yet</strong>
    <p>Unusual costs compare a finished month with the three months before it. They appear after the import has read four consecutive months of invoices.</p></div>
  return <section className={styles.comparison} aria-label="Unusual costs">
    <p>Customers whose Microsoft charges in a finished month were well above their usual level, or who added many seats. This is a hint to look at the lines, not a finding that something is wrong.</p>
    <form method="get" className="billing-row">
      <input type="hidden" name="tab" value="invoices" /><input type="hidden" name="view" value="unusual" />
      {[...new URLSearchParams(kept)].map(([name, value]) => <input key={name} type="hidden" name={name} value={value} />)}
      <label><span className="field-label">Invoice month</span>
        <select className="ui-input" name="month" defaultValue={month ?? ""}>
          {months.map(value => <option key={value} value={value}>{monthLabel(value)}</option>)}
        </select></label>
      <button className="ui-button ui-button-outline ui-button-size-default">Show month</button>
    </form>
    {!unusual.data ? failed("Unusual costs") : !unusual.data.complete
      ? <div className="notice-banner notice-banner-info" role="status"><span>Not enough data to compare {month ? monthLabel(month) : "this month"} yet. {unusual.data.reason}</span></div>
      : !unusual.data.changes.length
        ? <div className="empty-panel"><FileX size={20} aria-hidden="true" /><strong>No unusual costs in {month ? monthLabel(month) : "this month"}</strong>
          <p>{unusual.data.reason}</p></div>
        : <><p className="billing-note">{unusual.data.reason}</p>
          <UnusualCosts rows={changeRows(unusual.data, nameIndex(props.directory))} month={month!} kept={kept} /></>}
  </section>
}

/** The Microsoft invoices tab of Billing: setup, list, one invoice and unusual costs. */
export default function PartnerInvoicesPage(props: PartnerInvoiceView) {
  const { kept, view, sync, invoices } = props
  const list = invoices.data
  return <section className={`billing-page ${styles.page}`}>
    <h1 className="page-heading">Billing</h1>
    <BillingTabs tab="invoices" />
    {view === "invoice" ? <Invoices props={props} kept={kept} /> : <>
      <p className={styles.intro}>This is what Microsoft charges you: the monthly invoices that Microsoft sends to your company, with their lines. It is not an invoice to a customer.</p>
      <PartnerInvoiceSetup initial={sync} preview={props.preview} hasInvoices={Boolean(list?.length)} kept={kept} />
      <nav className="autopilot-workspace-tabs link-tabs" aria-label="Microsoft invoices">
        {tab("Invoices", tabHref(kept), view === "invoices")}
        {tab("Unusual costs", tabHref(kept, { view: "unusual" }), view === "unusual")}
        {tab("Billed cost", tabHref(kept, { view: "history" }), view === "history")}
      </nav>
      {props.view === "history" ? <BilledCostHistory customer={props.customer} history={props.history} invalid={props.invalid} kept={kept} />
        : view === "unusual" ? <Unusual props={props} kept={kept} /> : invoices.error && !list ? failed("Invoices")
        : list?.length ? <PartnerInvoiceList rows={list} kept={kept} comparisons={props.comparisons} />
        : <FirstRun sync={sync} />}
    </>}
  </section>
}

function FirstRun({ sync }: { sync: InvoiceSync | null }) {
  const [title, text] = !sync ? ["Invoices cannot be shown yet", "The import status could not be read. Reload the page to try again."]
    : !sync.enabled ? ["No Microsoft invoices yet", "Switch on Import Microsoft invoices daily above. The first run reads the last 24 months, one invoice at a time, so the history fills in over several hours or days. Or import one invoice by number."]
      : sync.state === "failed" ? ["Nothing imported yet", "The last check did not succeed. Read the message above, fix what it names and choose Check now. You can also import one invoice by number."]
        : ["The first import is under way", "Invoices appear here as they arrive. The last 24 months are read one invoice at a time, so the history fills in over several hours or days."]
  return <div className="empty-panel"><strong>{title}</strong><p>{text}</p></div>
}
