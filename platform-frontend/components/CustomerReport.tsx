"use client"

import { useEffect, useState, useSyncExternalStore, type ReactNode } from "react"
import { Button } from "@/components/ui/button"
import { count } from "@/lib/billing"
import { formatDate, formatDateTime, viennaDayNumber } from "@/lib/datetime"
import styles from "./CustomerReport.module.css"

type License = {
  name: string; quantity: number | null; cycle: string; renewal: string | null; renewalUnknown: boolean
  termEnd: string | null; noEndDate: boolean; autoRenew: boolean | null
  currency: string | null; sellingPrice: number | null
}
type Inventory = { readAt: string | null; syncFailed: boolean; stale: boolean }
type Request = {
  createdAt: string; kind: string; outcome: string; product: string | null; quantity: number | null
  seatDelta: number | null; renewalDate: string | null; completedAt: string | null
}

export type ServiceReport = {
  customer: string; month: string; asOf: string
  seats: {
    beforeAt: string | null; readAt: string | null; beforeUnreadable: boolean; unreadable: boolean
    items: { name: string; before: number | null; after: number | null; change: number | null }[]
  } | null
  licenses: Inventory & { showPrices: boolean; listMonth: string | null; items: License[] } | null
  requests: Request[] | null
  devices: Inventory & { count: number | null; changes: { kind: string; count: number }[]; incomplete: boolean } | null
  azure: { readAt: string | null; dataThrough: string | null; currency: string | null; amount: number | null; stale: boolean } | null
}

const label = (month: string) => new Date(month.slice(0, 7) + "-01T00:00:00Z")
  .toLocaleDateString("en-GB", { month: "long", year: "numeric", timeZone: "UTC" })
const quantity = (n: number | null) => n == null ? "Unknown" : count(n)
const signed = (n: number | null) => n != null && n > 0 ? "+" + count(n) : quantity(n)
const amount = (n: number | null, currency: string | null) => n == null || !currency ? "Unavailable"
  : n.toLocaleString("de-AT", { minimumFractionDigits: 2, maximumFractionDigits: 2 }) + " " + currency

function Rows({ headings, rows }: { headings: string[]; rows: ReactNode[][] }) {
  return <table>
    <thead><tr>{headings.map(title => <th key={title} scope="col">{title}</th>)}</tr></thead>
    <tbody>{rows.map((row, i) => <tr key={i}>
      {row.map((value, j) => <td key={headings[j]}><span aria-hidden="true">{headings[j]}</span><div>{value}</div></td>)}
    </tr>)}</tbody>
  </table>
}

function Warning({ inventory }: { inventory: Inventory }) {
  if (inventory.syncFailed) return <p>The last inventory update failed. These details may be out of date.</p>
  return inventory.readAt && inventory.stale ? <p>This inventory may be out of date. Check the last reading before using these figures.</p> : null
}

function term(item: License, today: string) {
  if (item.noEndDate) return "No end date"
  if (item.renewal) return "Renews " + formatDate(item.renewal)
  if (item.termEnd && item.termEnd < today) return "Term date passed " + formatDate(item.termEnd)
  if (item.autoRenew === false) return item.termEnd ? `Ends ${formatDate(item.termEnd)}, auto-renew off` : "End date unknown, auto-renew off"
  return item.termEnd ? `${formatDate(item.termEnd)}, auto-renew unknown` : "Unknown"
}

function requestRow(r: Request) {
  const change = r.quantity != null ? quantity(r.quantity) : r.seatDelta != null ? signed(r.seatDelta) : "—"
  const timing = r.renewalDate ? "At renewal " + formatDate(r.renewalDate)
    : r.completedAt ? "Completed " + formatDate(r.completedAt) : "—"
  return [<>{r.kind}{r.product && <div>{r.product}</div>}</>, formatDate(r.createdAt), change, timing, r.outcome]
}

export function Handout({ report, sender = "" }: { report: ServiceReport; sender?: string }) {
  const { customer, month, asOf, seats, licenses, requests, devices, azure } = report
  const generated = formatDateTime(asOf)
  const today = new Date(viennaDayNumber(Date.parse(asOf)) * 86_400_000).toISOString().slice(0, 10)
  const previous = label(new Date(Date.parse(month + "-01T00:00:00Z") - 86_400_000).toISOString())
  const period = label(month)
  return <article className={styles.sheet}>
    <header>
      <h1>{customer}</h1>
      <p>Service report · {period}</p>
      {sender && <p>Prepared by {sender}</p>}
      {today.startsWith(month) && <p>Month to date, until {formatDate(asOf)}</p>}
      <p>Prepared {generated} · Vienna time</p>
    </header>
    {seats && <section>
      <h2>License seats in {period}</h2>
      <p>{previous} · {formatDateTime(seats.beforeAt, seats.beforeUnreadable ? "Reading unavailable" : "No reading")}
        {" · "}{period} · {formatDateTime(seats.readAt, seats.unreadable ? "Reading unavailable" : "No reading")}</p>
      {(seats.beforeUnreadable || seats.unreadable) && <p>Some seat history could not be read. Changes are unknown.</p>}
      {!seats.readAt && !seats.unreadable && <p>No seat history is available for {period}.</p>}
      {!seats.beforeAt && seats.readAt && !seats.beforeUnreadable && <p>Changes are unknown because {previous} has no reading.</p>}
      {seats.items.length ? <Rows headings={["Product", previous, period, "Net change"]}
        rows={seats.items.map(s => [s.name, quantity(s.before), quantity(s.after), signed(s.change)])} />
        : seats.readAt && <p>No active seat products in the available readings.</p>}
    </section>}
    {requests && <section>
      <h2>Requests opened in {period}</h2>
      <p>Outcomes as of {generated}. Requests opened in earlier months are not listed.</p>
      {requests.length ? <Rows headings={["Request and product", "Opened", "Seats", "Timing", "Current outcome"]}
        rows={requests.map(requestRow)} /> : <p>No saved requests for this month.</p>}
    </section>}
    {devices && <section>
      <h2>Devices</h2>
      <p>Inventory · {formatDateTime(devices.readAt, "No reading")} · Activity checked {generated}</p>
      <Warning inventory={devices} />
      <p>{devices.count == null ? "Device count unavailable." : `Devices at the latest read · ${count(devices.count)}`}</p>
      {devices.incomplete && <p>Some device results could not be read. Counts may be incomplete.</p>}
      {devices.changes.length ? <Rows headings={["Recorded activity in " + period, "Devices"]}
        rows={devices.changes.map(c => [c.kind, count(c.count)])} /> : !devices.incomplete && <p>No device results recorded for this month.</p>}
      <p>Counts include successful changes recorded in STYRIMP. Historical device counts are unavailable.</p>
    </section>}
    {azure && <section>
      <h2>Billed Azure usage in {period}</h2>
      {azure.readAt ? <>
        <p>Data through {formatDate(azure.dataThrough, "unknown")} · Read {formatDateTime(azure.readAt)}</p>
        {azure.stale && <p>These estimates may be out of date. The last successful snapshot is shown.</p>}
        <p>Estimated total before tax · <span className={styles.amount}>{amount(azure.amount, azure.currency)}</span></p>
      </> : <p>No billed usage available as of {generated}.</p>}
      <p>Excludes reservations and savings plans.</p>
    </section>}
    {licenses && <section>
      <h2>Active licenses and upcoming renewals</h2>
      <p>Latest inventory · {formatDateTime(licenses.readAt, "No reading")} · Renewal dates use the auto-renew setting.</p>
      <Warning inventory={licenses} />
      {licenses.showPrices && <p>Estimated total per subscription before tax as of {generated}.
        {" "}{licenses.listMonth ? `Price list for ${label(licenses.listMonth)}.` : "No current price list available."}</p>}
      {licenses.items.length ? <Rows headings={["Subscription", "Seats", "Billing cycle", "Term and renewal", ...(licenses.showPrices ? ["Total per billing cycle"] : [])]}
        rows={licenses.items.map(s => [s.name, quantity(s.quantity), s.cycle, term(s, today),
          ...(licenses.showPrices ? [amount(s.sellingPrice, s.currency)] : [])])} />
        : <p>{licenses.readAt ? "No active license subscriptions at the last read." : "License inventory unavailable."}</p>}
    </section>}
    {!seats && !requests && !devices && !azure && !licenses && <p>No services are visible for this customer.</p>}
    <footer>This report is not an invoice.</footer>
  </article>
}

type Props = {
  customerId: string; signedInAt?: string; back: string; months: string[]; selected: string; report: ServiceReport | null; invalid: boolean
}

// The optional sender never enters a URL, a form field with a name, or a request body.
const unchanged = () => () => {}
const readSender = (key: string) => {
  try { return window.sessionStorage.getItem(key)?.slice(0, 200) ?? "" } catch { return "" }
}

export function CustomerReport({ customerId, signedInAt, back, months, selected, report, invalid }: Props) {
  const [month, setMonth] = useState(selected)
  const ready = report && report.month === month
  const key = signedInAt && `styrimp:report-sender:${signedInAt}:${customerId}`
  const saved = useSyncExternalStore(unchanged, () => key ? readSender(key) : "", () => "")
  const [edited, setEdited] = useState<string>()
  const sender = edited ?? saved
  const title = ready ? `${report.customer} - Service report ${report.month}` : null
  useEffect(() => {
    if (!title) return
    const original = document.title
    document.title = title
    return () => { if (document.title === title) document.title = original }
  }, [title])
  function updateSender(text: string) {
    setEdited(text)
    if (!key) return
    try { window.sessionStorage.setItem(key, text) } catch { /* Still usable until the next page load. */ }
  }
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
      <label className={styles.sender}>Prepared by (optional)
        <input type="text" autoComplete="off" maxLength={200} value={sender} onChange={event => updateSender(event.target.value)} />
      </label>
      {ready && <p>Turn off headers and footers in the print dialog to leave out the console address.</p>}
    </form>
    {ready ? <Handout report={report} sender={sender.trim()} /> : month !== selected || invalid
      ? <p role="status">Choose a month and select Preview report.</p>
      : <p role="alert">Could not read the service report. Try again or return to the customer to check access.</p>}
  </main>
}
