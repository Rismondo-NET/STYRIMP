"use client"

import { useContext, useMemo, useState } from "react"
import { Building2 } from "lucide-react"
import { ConsoleUserId } from "@/components/AlertProvider"
import { InventoryTable, type Column } from "@/components/inventory/InventoryTable"
import { Button } from "@/components/ui/button"
import { count, date, estimateStatus } from "@/lib/billing"
import { statusCategories } from "@/lib/inventory-table"
import {
  amount, incompleteTotal, missing, rate, salesCsv, salesFields, salesPeriod, salesRows,
  type RecurringSales, type SalesRow, type SalesTotal,
} from "@/lib/recurring-sales"
import { BillingTabs } from "./AzureUsage"

function download(rows: SalesRow[], keys: string[], asOf: string) {
  const blob = new Blob(["\uFEFF", salesCsv(rows, keys, asOf)], { type: "text/csv;charset=utf-8" })
  const link = document.createElement("a")
  link.href = URL.createObjectURL(blob)
  link.download = "recurring-sales-estimate.csv"
  link.click()
  setTimeout(() => URL.revokeObjectURL(link.href), 1000)
}

function summary(total: SalesTotal, stale: boolean) {
  return <div key={salesPeriod(total)} className="billing-totals">
    <strong>{salesPeriod(total)}</strong>
    <span>Selling price <strong>{amount(total, "sellingPrice")}</strong></span>
    <span>Partner cost <strong>{amount(total, "partnerCost")}</strong></span>
    <span>Margin <strong>{amount(total, "margin")}{total.marginPercent !== null && ` · ${rate(total)}`}</strong></span>
    <span>{count(total.subscriptions - total.unpriced)} of {count(total.subscriptions)} stored subscriptions priced{incompleteTotal(total, stale) && " · Incomplete"}</span>
  </div>
}

const columns: Column<SalesRow>[] = [
  { key: "name", label: salesFields.name, width: 240, min: 145, max: 480, text: r => r.customer.name },
  ...(["sellingPrice", "partnerCost", "margin", "costWithoutSellingPrice"] as const).map(key => ({
    key, label: salesFields[key], width: 140, min: 100, max: 320,
    text: (r: SalesRow) => amount(r.total, key), sort: (r: SalesRow) => r.total?.[key],
  })),
  { key: "marginPercent", label: salesFields.marginPercent, width: 114, min: 95, max: 230, text: r => rate(r.total), sort: r => r.total?.marginPercent },
  { key: "unpriced", label: salesFields.unpriced, width: 115, min: 95, max: 230, text: missing, sort: r => r.total?.unpriced },
  { key: "inventory", label: salesFields.inventory, width: 145, min: 100, max: 300, text: r => r.inventory, sort: r => r.customer.subscriptionsReadAt },
  { key: "markup", label: salesFields.markup, width: 120, min: 95, max: 240, text: r => r.customer.markupMissing ? "Missing" : "Set" },
  { key: "subscriptions", label: salesFields.subscriptions, width: 155, min: 115, max: 280, text: r => r.total ? count(r.total.subscriptions) : r.customer.subscriptionsReadAt ? "0" : "—",
    sort: r => r.total?.subscriptions },
]

function SalesInventory({ report }: { report: RecurringSales }) {
  const user = useContext(ConsoleUserId)
  const rows = useMemo(() => salesRows(report), [report])
  const [search, setSearch] = useState("")
  const [view, setView] = useState("")
  const [period, setPeriod] = useState("")
  const term = search.trim().toLowerCase()
  const matching = rows.filter(r => (!period || r.period === period) && (!term ||
    [r.customer.name, r.period, r.state, r.inventory, r.customer.markupMissing ? "Markup missing" : ""]
      .some(value => value.toLowerCase().includes(term))))
  const filter = statusCategories(rows, matching, row => row.state, view)
  return <InventoryTable<SalesRow> label="Recurring license sales by customer and billing cycle" noun="estimates"
    storageKey={`styrimp:inventory:recurring-sales:${user}`} selectable={false}
    columns={columns} rows={filter.rows} defaults={{ keys: ["name", "sellingPrice", "partnerCost", "margin", "marginPercent", "unpriced", "inventory"], widths: {}, height: 56 }}
    identity={r => ({ icon: <Building2 size={20} aria-hidden="true" />, secondary: <>
      {r.period}{r.state === "Incomplete" && " · Incomplete"}{r.customer.markupMissing && " · Markup missing"}
    </> })}
    category={{ ...filter, label: "Customer estimate", change: setView }}
    filters={report.totals.length ? [{ label: "Billing cycle", value: period, change: setPeriod,
      options: { "": "All cycles", ...Object.fromEntries(report.totals.map(t => [salesPeriod(t), salesPeriod(t)])) } }] : []}
    search={search} placeholder="Search estimates" onSearch={setSearch} clear={() => { setSearch(""); setView(""); setPeriod("") }}
    empty={<p className="empty-panel">No matching estimates. Try another search or clear the filters.</p>}
    localExport={(matches, keys) => <div className="billing-heading billing-list-heading">
      <h2>Customer estimates</h2>
      <Button variant="outline" disabled={!matches.length} onClick={() => download(matches, keys, report.asOf)}>Export CSV · {count(matches.length)} matching {matches.length === 1 ? "row" : "rows"}</Button>
    </div>}
    details={r => <>
      <div><span>Estimate</span>{r.state}</div>
      <div><span>Billing cycle</span>{r.period}</div>
      {r.total && <>
        <div><span>Priced subscriptions</span>{count(r.total.subscriptions - r.total.unpriced)} of {count(r.total.subscriptions)}</div>
        <div><span>Selling price</span>{amount(r.total, "sellingPrice")}</div>
        <div><span>Partner cost</span>{amount(r.total, "partnerCost")}</div>
        <div><span>Margin</span>{amount(r.total, "margin")}{r.total.marginPercent !== null && ` · ${rate(r.total)}`}</div>
        {r.total.costWithoutSellingPrice !== null && <div><span>Cost excluded without a selling price</span>{amount(r.total, "costWithoutSellingPrice")}</div>}
      </>}
      {r.customer.unpriced > 0 && <div><span>Unpriced across all cycles</span>{count(r.customer.unpriced)}</div>}
      {r.customer.markupMissing && <p>Set a default or customer markup to calculate selling prices.</p>}
      <p>{estimateStatus(r.customer)}</p>
      {r.customer.inventoryStale && <p>Sync this customer’s licenses to check the inventory.</p>}
    </>}
    actions={r => <a className="ui-button ui-button-default ui-button-size-default" href={`?tab=licenses&customerId=${encodeURIComponent(r.customer.id)}`}>Open estimate</a>} />
}

export default function RecurringSalesPage({ report }: { report: RecurringSales | null }) {
  const stale = report?.customers.filter(c => c.inventoryStale).length ?? 0
  const omitted = report?.notIncluded ? <p className="notice-banner notice-banner-info">
    {count(report.notIncluded)} active {report.notIncluded === 1 ? "customer is" : "customers are"} not included. Licenses is off and no subscriptions have been read.
  </p> : null
  return <section className="billing-page">
    <h1 className="page-heading">Billing</h1>
    <BillingTabs tab="recurring-sales" />
    {!report ? <div role="alert" className="empty-panel">Recurring sales could not be loaded. Reload the page to try again.</div>
      : !report.customers.length ? <><div className="empty-panel">No active customers with licenses. Turn on Licenses for a customer and sync to see estimates.</div>{omitted}</> : <>
        <div className="billing-heading">
          <h2>Active customers with licenses · {count(report.customers.length)}</h2>
          <p>Calculated {date(report.asOf, true)} Vienna time</p>
        </div>
        <p>Estimate at current list prices. Running terms keep their original price. Excludes VAT, Azure usage and actual invoices.</p>
        {report.incomplete && <p className="notice-banner notice-banner-warning">
          Incomplete estimate. {report.unpriced > 0 && `${count(report.unpriced)} ${report.unpriced === 1 ? "subscription has" : "subscriptions have"} no selling price. `}
          {stale > 0 && `Inventory is missing or may be out of date for ${count(stale)} ${stale === 1 ? "customer" : "customers"}. `}
          Open a customer to check the details.
        </p>}
        {omitted}
        {report.totals.length ? <>
          <p className="billing-note">Totals cover all these customers, regardless of filters. Only subscriptions with both prices count. Margin % is margin divided by selling price.</p>
          {report.totals.map(total => summary(total, stale > 0))}
        </> : <p>No active subscriptions in the stored inventory. Sync licenses to check for changes.</p>}
        <SalesInventory report={report} />
      </>}
  </section>
}
