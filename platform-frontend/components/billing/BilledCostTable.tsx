"use client"

import { Receipt } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import { count } from "@/lib/billing"
import {
  differenceText, frequencyLabels, frequencyNotes, plural, quantityText, sideText,
  type HistorySide, type HistoryTableRow,
} from "@/lib/billed-history"
import { amount, monthLabel, tabHref } from "@/lib/partner-invoices"
import styles from "./PartnerInvoices.module.css"

function Month({ label, side, currency }: { label: string; side: HistorySide | null; currency: string }) {
  return <>
    <h3>{label}</h3>
    {!side ? <p>No verified invoice in {currency} was imported for this month, so there is no figure. This is not zero.</p> : <>
      <div><span>Billed</span>{sideText(side, currency)}</div>
      <div><span>Quantity</span>{quantityText(side)}</div>
      <div><span>Lines</span>{count(side.lines)}</div>
      <div><span>Credits</span>{side.creditLines ? `${amount(side.credit, currency)} · ${plural(side.creditLines, "line")}` : "None"}</div>
      <div><span>Other charges</span>{side.changeLines ? `${amount(side.change, currency)} · ${plural(side.changeLines, "line")}` : "None"}</div>
    </>}
  </>
}

const quantityLine = (side: HistorySide | null) => side && side.lines ? `Quantity ${quantityText(side)}` : ""

/** The amount of one month with its quantity beneath, so both stay in one row of normal height. */
function Cell({ side, currency }: { side: HistorySide | null; currency: string }) {
  return <>{sideText(side, currency)}{quantityLine(side) && <small>{quantityLine(side)}</small>}</>
}

/** The billed amount and quantity of each month for every product, SKU, currency and billing frequency. */
export default function BilledCostTable({ rows, from, to, kept }: { rows: HistoryTableRow[]; from: string; to: string; kept: string }) {
  const a = monthLabel(from), b = monthLabel(to)
  return <SettingsInventory<HistoryTableRow> table="billed-cost" noun="products" label={`Billed cost per product, ${a} and ${b}`} rows={rows}
    category="Billing" status={row => frequencyLabels[row.frequency]} icon={<Receipt size={20} aria-hidden="true" />}
    secondary={row => `${row.skuName || row.skuId} · ${row.currency}`} keys={["product", "frequency", "from", "to", "difference"]}
    columns={[
      { key: "product", label: "Product", width: 260, min: 150, max: 460, text: row => row.name },
      { key: "frequency", label: "Billing", width: 150, min: 110, max: 260, text: row => frequencyLabels[row.frequency] },
      { key: "from", label: `Billed ${a}`, width: 170, min: 120, max: 280, text: row => `${sideText(row.from, row.currency)} ${quantityLine(row.from)}`,
        sort: row => row.from?.amount, cell: row => <Cell side={row.from} currency={row.currency} /> },
      { key: "to", label: `Billed ${b}`, width: 170, min: 120, max: 280, text: row => `${sideText(row.to, row.currency)} ${quantityLine(row.to)}`,
        sort: row => row.to?.amount, cell: row => <Cell side={row.to} currency={row.currency} /> },
      { key: "difference", label: "Difference", width: 150, min: 110, max: 260, text: row => differenceText(row.difference, row.currency), sort: row => row.difference },
      { key: "currency", label: "Currency", width: 110, min: 80, max: 200, text: row => row.currency },
      { key: "ids", label: "Product and SKU ID", width: 200, min: 120, max: 360, text: row => `${row.productId} / ${row.skuId}` },
    ]}
    details={row => <>
      <p>{frequencyLabels[row.frequency]}. {frequencyNotes[row.frequency]}</p>
      <div><span>Product</span>{row.productId} / {row.skuId}</div>
      <div><span>Currency</span>{row.currency}</div>
      <Month label={a} side={row.from} currency={row.currency} />
      <Month label={b} side={row.to} currency={row.currency} />
      <h3>Difference</h3>
      <div><span>{b} minus {a}</span>{differenceText(row.difference, row.currency)}</div>
      <p className={styles.muted}>Before tax, as on the invoice lines. Credits and other charges, such as added seats, are part of the amount. The quantity counts regular charges only. Compare the lines with Partner Center.</p>
    </>}
    actions={() => <a className="ui-button ui-button-default ui-button-size-default" href={tabHref(kept)}>Show invoices</a>} />
}
