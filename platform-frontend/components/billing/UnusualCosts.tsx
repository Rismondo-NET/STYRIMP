"use client"

import { TrendingUp } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import { count } from "@/lib/billing"
import { amount, chargeLabel, chargeWord, invoiceHref, monthLabel, noSubscription, quantity, signed, type ChangeRow } from "@/lib/partner-invoices"
import styles from "./PartnerInvoices.module.css"

const shownLines = 25
const shownChanges = 25
const direction = (value: number) => value > 0 ? "higher" : "lower"

function Alert({ title, alert, unit }: { title: string; alert: NonNullable<ChangeRow["cost"]>; unit: (value: number) => string }) {
  return <>
    <h3>{title}</h3>
    <div><span>Usual</span>{unit(alert.median)}</div>
    <div><span>This month</span>{unit(alert.current)}</div>
    <div><span>Change</span>{alert.delta > 0 ? "+" : ""}{unit(alert.delta)}</div>
    <p>{alert.reason}</p>
  </>
}

/** Customers whose Microsoft charges in a closed month were far from their usual level. */
export default function UnusualCosts({ rows, month, kept }: { rows: ChangeRow[]; month: string; kept: string }) {
  return <SettingsInventory<ChangeRow> table="partner-invoice-unusual" noun="customers" label={`Unusual costs for ${monthLabel(month)}`} rows={rows}
    category="What changed" status={row => row.what} icon={<TrendingUp size={20} aria-hidden="true" />}
    secondary={row => row.currency} keys={["customer", "what", "usual", "current", "difference", "seats"]}
    columns={[
      { key: "customer", label: "Customer", width: 230, min: 145, max: 440, text: row => row.customer },
      { key: "what", label: "What changed", width: 170, min: 120, max: 300, text: row => `${row.what} ${direction(row.cost?.delta ?? row.seats?.delta ?? 0)} than usual` },
      { key: "usual", label: "Usual cost", width: 140, min: 100, max: 260, text: row => row.cost ? amount(row.cost.median, row.currency) : "—", sort: row => row.cost?.median },
      { key: "current", label: "Cost this month", width: 150, min: 110, max: 280, text: row => row.cost ? amount(row.cost.current, row.currency) : "—", sort: row => row.cost?.current },
      { key: "difference", label: "Difference", width: 140, min: 100, max: 260, text: row => row.cost ? signed(row.cost.delta, row.currency) : "—", sort: row => row.cost?.delta },
      { key: "seats", label: "Seats (usual)", width: 140, min: 100, max: 260, text: row => row.seats ? `${quantity(row.seats.current)} (${quantity(row.seats.median)})` : "—", sort: row => row.seats?.current },
      { key: "currency", label: "Currency", width: 110, min: 80, max: 200, text: row => row.currency },
    ]}
    details={row => <>
      <p>This is a hint to look at the lines, not a finding that something is wrong. Charges in {row.currency} are never added to charges in another currency.</p>
      {row.cost && <Alert title="Cost" alert={row.cost} unit={value => amount(value, row.currency)} />}
      {row.seats && <Alert title="Seats" alert={row.seats} unit={quantity} />}
      <h3>What changed</h3>
      {row.baseline ? <>
        <p className={styles.muted}>Compared with the invoices of {monthLabel(row.baseline)}, the latest month at the usual cost. Before tax.</p>
        {row.contributions.length ? <ul className={styles.changes}>{row.contributions.slice(0, shownChanges).map((c, i) => <li key={i}>
          <strong>{signed(c.delta, row.currency)}</strong>
          <span>{chargeLabel(c.chargeType)} · {c.productId} / {c.skuId}</span>
          <small>{chargeWord(c.chargeType) && `${chargeWord(c.chargeType)} · `}{c.subscriptionId || noSubscription}</small>
        </li>)}</ul> : <p>No charge differs from that month.</p>}
        {row.contributions.length > shownChanges && <p className={styles.muted}>{count(row.contributions.length - shownChanges)} smaller changes are not shown.</p>}
      </> : <p>No earlier month had exactly the usual cost, so the charges are not compared one by one. The lines below are the charges of this month.</p>}
      <h3>Lines behind it</h3>
      <ul className={styles.changes}>{row.lines.slice(0, shownLines).map(line => <li key={line.invoiceNumber + line.lineNumber}>
        <strong>{amount(line.subtotal, row.currency)}</strong>
        <span>{chargeLabel(line.chargeType)} · {line.productId} / {line.skuId}</span>
        <small><a className="summary-link" href={invoiceHref(line.invoiceNumber, "lines", { customer: row.customerId, subscription: line.subscriptionId || undefined, chargeType: line.chargeType }, kept)}>
          Invoice {line.invoiceNumber}, line {count(line.lineNumber)}</a> · {chargeWord(line.chargeType) && `${chargeWord(line.chargeType)} · `}{line.subscriptionId || noSubscription}</small>
      </li>)}</ul>
      {row.lines.length > shownLines && <p className={styles.muted}>The {count(shownLines)} largest of {count(row.lines.length)} lines are shown. Open an invoice for the rest.</p>}
    </>} />
}
