"use client"

import { useState } from "react"
import { Button } from "@/components/ui/button"
import { count } from "@/lib/billing"
import { formatDate, formatDateTime } from "@/lib/datetime"
import styles from "./CustomerReport.module.css"

type License = {
  name: string; quantity: number | null; cycle: string; renewal: string | null; renewalUnknown: boolean
  currency: string | null; sellingPrice: number | null
}

export type ServiceReport = {
  customer: string; month: string; asOf: string
  seats: {
    beforeAt: string | null; readAt: string | null
    items: { name: string; before: number | null; after: number | null; change: number | null }[]
  } | null
  licenses: { readAt: string | null; syncFailed: boolean; showPrices: boolean; listMonth: string | null; items: License[] } | null
  requests: { createdAt: string; kind: string; outcome: string }[] | null
  devices: { readAt: string | null; count: number | null; changes: { kind: string; count: number }[] } | null
  azure: { readAt: string | null; dataThrough: string | null; currency: string | null; amount: number | null } | null
}

const label = (month: string) => new Date(month.slice(0, 7) + "-01T00:00:00Z")
  .toLocaleDateString("en-GB", { month: "long", year: "numeric", timeZone: "UTC" })
const quantity = (n: number | null) => n == null ? "Unknown" : count(n)
const amount = (n: number | null, currency: string | null) => n == null || !currency ? "Unavailable"
  : n.toLocaleString("de-AT", { minimumFractionDigits: 2, maximumFractionDigits: 2 }) + " " + currency

function Rows({ headings, rows }: { headings: string[]; rows: string[][] }) {
  return <table>
    <thead><tr>{headings.map(title => <th key={title} scope="col">{title}</th>)}</tr></thead>
    <tbody>{rows.map((row, i) => <tr key={i}>
      {row.map((value, j) => <td key={headings[j]}><span aria-hidden="true">{headings[j]}</span>{value}</td>)}
    </tr>)}</tbody>
  </table>
}

export function Handout({ report }: { report: ServiceReport }) {
  const { customer, month, asOf, seats, licenses, requests, devices, azure } = report
  const generated = formatDateTime(asOf)
  return <article className={styles.sheet}>
    <header>
      <h1>{customer}</h1>
      <p>Service report · {label(month)}</p>
      <p>Prepared {generated} · Vienna time</p>
    </header>
    {seats && <section>
      <h2>License seats in {label(month)}</h2>
      <p>Previous month · {formatDateTime(seats.beforeAt, "No reading")} · Selected month · {formatDateTime(seats.readAt, "No reading")}</p>
      {!seats.readAt ? <p>No seat history is available for this month.</p> : <>
        {!seats.beforeAt && <p>Changes are unknown because the previous month has no reading.</p>}
        {seats.items.length ? <Rows headings={["Subscription", "Previous", "Selected", "Net change"]}
          rows={seats.items.map(s => [s.name, quantity(s.before), quantity(s.after), s.change != null && s.change > 0 ? "+" + count(s.change) : quantity(s.change)])} />
          : <p>No active seat subscriptions in the available readings.</p>}
      </>}
    </section>}
    {requests && <section>
      <h2>Requests opened in {label(month)}</h2>
      <p>Outcomes as of {generated}</p>
      {requests.length ? <Rows headings={["Request", "Opened", "Current outcome"]}
        rows={requests.map(r => [r.kind, formatDate(r.createdAt), r.outcome])} /> : <p>No saved requests for this month.</p>}
    </section>}
    {devices && <section>
      <h2>Devices</h2>
      <p>Inventory · {formatDateTime(devices.readAt, "No reading")} · Activity checked {generated}</p>
      <p>{devices.count == null ? "Device count unavailable." : `Devices at the latest read · ${count(devices.count)}`}</p>
      {devices.changes.length ? <Rows headings={["Recorded activity in " + label(month), "Count"]}
        rows={devices.changes.map(c => [c.kind, count(c.count)])} /> : <p>No successful device changes recorded for this month.</p>}
      <p>Only operations recorded in STYRIMP are included. Historical device counts are unavailable.</p>
    </section>}
    {azure && <section>
      <h2>Billed Azure usage in {label(month)}</h2>
      {azure.readAt ? <>
        <p>Data through {formatDate(azure.dataThrough, "unknown")} · Read {formatDateTime(azure.readAt)}</p>
        <p>Estimated selling price before tax · {amount(azure.amount, azure.currency)}</p>
      </> : <p>No billed usage available as of {generated}.</p>}
    </section>}
    {licenses && <section>
      <h2>Active licenses and upcoming renewals</h2>
      <p>Latest inventory · {formatDateTime(licenses.readAt, "No reading")} · Renewal dates use the auto-renew setting.</p>
      {licenses.syncFailed && <p>The last inventory update failed. These details may be out of date.</p>}
      {licenses.showPrices && <p>Estimated selling prices per billing cycle before tax as of {generated}.
        {" "}{licenses.listMonth ? `Price list for ${label(licenses.listMonth)}.` : "No current price list available."}</p>}
      {licenses.items.length ? <Rows headings={["Subscription", "Seats", "Billing cycle", "Auto-renewal", ...(licenses.showPrices ? ["Price"] : [])]}
        rows={licenses.items.map(s => [s.name, quantity(s.quantity), s.cycle, formatDate(s.renewal, s.renewalUnknown ? "Unknown" : "None"),
          ...(licenses.showPrices ? [amount(s.sellingPrice, s.currency)] : [])])} />
        : <p>{licenses.readAt ? "No active license subscriptions at the last read." : "License inventory unavailable."}</p>}
    </section>}
    {!seats && !requests && !devices && !azure && !licenses && <p>No services are visible for this customer.</p>}
  </article>
}

type Props = {
  customerId: string; back: string; months: string[]; selected: string; report: ServiceReport | null; invalid: boolean
}

export function CustomerReport({ customerId, back, months, selected, report, invalid }: Props) {
  const [month, setMonth] = useState(selected)
  const ready = report && report.month === month
  return <main className={styles.page}>
    <form method="get" className={styles.controls}>
      <a className="summary-link" href={back}>Back to customer</a>
      <input type="hidden" name="customerId" value={customerId} />
      <label>Report month
        <select name="month" value={month} onChange={event => setMonth(event.target.value)}>
          {months.map(value => <option key={value} value={value}>{label(value)}</option>)}
        </select>
      </label>
      <Button type="submit" variant={ready ? "outline" : "default"}>{ready ? "Refresh report" : "Preview report"}</Button>
      <Button type="button" disabled={!ready} onClick={() => window.print()}>Print or save PDF</Button>
      {ready && <p>Turn off headers and footers in the print dialog to leave out the console address.</p>}
    </form>
    {ready ? <Handout report={report} /> : month !== selected || invalid
      ? <p role="status">Choose a month and select Preview report.</p>
      : <p role="alert">Could not read the service report. Try again or return to the customer to check access.</p>}
  </main>
}
