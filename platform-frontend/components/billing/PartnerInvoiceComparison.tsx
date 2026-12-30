"use client"

import { Building2 } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import { Badge } from "@/components/ui/badge"
import { amount, comparisonBadges, comparisonLabels, invoiceHref, noSubscription, signed, type CheckRow, type Comparison } from "@/lib/partner-invoices"
import styles from "./PartnerInvoices.module.css"

const badge = (result: Comparison) => <Badge variant={comparisonBadges[result]}>{comparisonLabels[result]}</Badge>

/** Billed and expected amounts per customer and subscription. A difference is a hint to look at the lines. */
export default function PartnerInvoiceComparison({ number, rows, kept }: { number: string; rows: CheckRow[]; kept: string }) {
  return <SettingsInventory<CheckRow> table="partner-invoice-comparison" noun="subscriptions" label="Comparison per customer and subscription" rows={rows}
    category="Result" status={row => comparisonLabels[row.result]} icon={<Building2 size={20} aria-hidden="true" />}
    secondary={row => row.subscriptionId || noSubscription} keys={["customer", "result", "billed", "expected", "delta", "reason"]}
    columns={[
      { key: "customer", label: "Customer", width: 200, min: 140, max: 420, text: row => row.customer },
      { key: "subscription", label: "Subscription", width: 230, min: 140, max: 420, text: row => row.subscriptionId || noSubscription },
      { key: "result", label: "Result", width: 150, min: 120, max: 280, text: row => comparisonLabels[row.result], cell: row => badge(row.result) },
      { key: "billed", label: "Billed", width: 115, min: 100, max: 240, text: row => amount(row.billed, row.currency), sort: row => row.billed },
      { key: "expected", label: "Expected", width: 115, min: 100, max: 240, text: row => amount(row.expected, row.currency), sort: row => row.expected },
      { key: "delta", label: "Difference", width: 115, min: 100, max: 240, text: row => signed(row.delta, row.currency), sort: row => row.delta },
      { key: "reason", label: "Reason", width: 300, min: 180, max: 640, text: row => row.reason },
      { key: "customerResult", label: "Customer result", width: 170, min: 120, max: 280, text: row => comparisonLabels[row.customerResult] },
    ]}
    details={row => <>
      <div><span>Result</span>{badge(row.result)}</div>
      <p>{row.reason}</p>
      <div><span>Subscription</span>{row.subscriptionId || noSubscription}</div>
      <div><span>Billed</span>{amount(row.billed, row.currency)}</div>
      <div><span>Expected</span>{amount(row.expected, row.currency)}</div>
      <div><span>Difference</span>{signed(row.delta, row.currency)}</div>
      {row.tolerance != null && <div><span>Tolerance</span>{amount(row.tolerance, row.currency)}</div>}
      {row.tax != null && <div><span>Tax</span>{amount(row.tax, row.currency)}</div>}
      <p className={styles.muted}>Amounts before tax. The difference is the billed amount minus STYRIMP&apos;s estimate. Tax is shown separately.</p>
      <h3>Customer</h3>
      <div><span>Name</span>{row.customer}</div>
      <div><span>Overall</span>{badge(row.customerResult)}</div>
      <p>{row.customerReason}</p>
      <p className={styles.muted}>A difference or a missing check does not say which side is right. Compare the lines with Partner Center.</p>
    </>}
    actions={row => <a className="ui-button ui-button-default ui-button-size-default"
      href={invoiceHref(number, "lines", { tenant: row.tenantId, subscription: row.subscriptionId || undefined }, kept)}>Show lines</a>} />
}
