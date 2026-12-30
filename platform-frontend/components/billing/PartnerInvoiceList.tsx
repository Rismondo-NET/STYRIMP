"use client"

import { useState } from "react"
import { useQuery } from "@tanstack/react-query"
import { FileText } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import { Badge } from "@/components/ui/badge"
import { count, date, money, request } from "@/lib/billing"
import {
  comparisonBadges, comparisonCounts, comparisonLabels, csvPath, invoiceHref, invoiceState, unverified, verified,
  type Comparison, type Invoice, type Reconciliation,
} from "@/lib/partner-invoices"
import styles from "./PartnerInvoices.module.css"

export function ResultBadge({ result }: { result: Comparison }) {
  return <Badge variant={comparisonBadges[result]}>{comparisonLabels[result]}</Badge>
}

/** What the comparison of one invoice says. It is read when the details open, not for every row. */
function ComparisonSummary({ number, preview, seen }: { number: string; preview?: Reconciliation; seen: (number: string, result: Comparison) => void }) {
  const { data, isError, isPending, refetch } = useQuery({
    queryKey: ["partner-invoice-comparison", number, !!preview],
    queryFn: async ({ signal }) => {
      const report = preview ?? await request<Reconciliation>(`/partner-invoices/${encodeURIComponent(number)}/reconciliation`, undefined, signal)
      seen(number, report.result)
      return report
    },
    retry: false, gcTime: 0, refetchOnWindowFocus: false,
  })
  if (isPending) return <p role="status">Comparing with STYRIMP&apos;s figures...</p>
  if (isError) return <p role="alert">The comparison could not be loaded. <button type="button" className="summary-link" onClick={() => void refetch()}>Try again</button></p>
  const counts = comparisonCounts(data)
  return <>
    <div><span>Result</span><ResultBadge result={data.result} /></div>
    <p>{data.reason}</p>
    {data.customers.length > 0 ? <div><span>Subscriptions</span><span>{count(counts.match)} match · {count(counts.difference)} differ · {count(counts.cannotCheck)} cannot be checked</span></div>
      : <p className={styles.muted}>This invoice has no subscriptions to compare yet.</p>}
  </>
}

type Row = Invoice & { id: string }

export default function PartnerInvoiceList({ rows, kept, comparisons }: {
  rows: Invoice[]; kept: string
  /** Fixture comparisons, by invoice number. Only for the preview. */
  comparisons?: Record<string, Reconciliation>
}) {
  const [results, setResults] = useState<Record<string, Comparison>>({})
  const single = new Set(rows.map(row => row.currency)).size < 2
  const result = (row: Row) => row.comparison ?? results[row.invoiceNumber]
  const comparison = (row: Row) => { const value = result(row); return value ? comparisonLabels[value] : "Open to see" }
  return <SettingsInventory<Row> table="partner-invoices" noun="invoices" label="Microsoft invoices" rows={rows.map((row): Row => ({ ...row, id: row.invoiceNumber }))}
    category="Verification" status={row => invoiceState(row)} icon={<FileText size={20} aria-hidden="true" />}
    secondary={row => row.currency} keys={["number", "date", "amount", "lines", "state", "comparison"]}
    columns={[
      { key: "number", label: "Invoice number", width: 210, min: 140, max: 420, text: row => row.invoiceNumber },
      { key: "date", label: "Issue date", width: 130, min: 100, max: 220, text: row => date(row.invoiceDate), sort: row => row.invoiceDate },
      { key: "amount", label: "Amount", width: 150, min: 110, max: 260, text: row => money(row.total, row.currency), ...(single ? { sort: row => row.total } : { sortable: false as const }) },
      { key: "lines", label: "Lines", width: 90, min: 70, max: 160, text: row => count(row.lineCount), sort: row => row.lineCount },
      { key: "state", label: "State", width: 250, min: 150, max: 380, text: row => invoiceState(row),
        cell: row => <Badge variant={row.complete ? "success" : "neutral"}>{invoiceState(row)}</Badge> },
      { key: "comparison", label: "Comparison", width: 170, min: 120, max: 300, text: comparison,
        cell: row => { const value = result(row); return value ? <ResultBadge result={value} /> : <span className={styles.muted}>Open to see</span> } },
      { key: "subtotal", label: "Subtotal", width: 140, min: 100, max: 260, text: row => money(row.subtotal, row.currency) },
      { key: "tax", label: "Tax", width: 120, min: 90, max: 220, text: row => money(row.tax, row.currency) },
      { key: "imported", label: "Imported (Vienna time)", width: 190, min: 130, max: 300, text: row => date(row.importedAt, true) },
    ]}
    details={row => <>
      <div><span>Issue date</span>{date(row.invoiceDate)}</div>
      <div><span>Total</span>{money(row.total, row.currency)}</div>
      <div><span>Subtotal</span>{money(row.subtotal, row.currency)}</div>
      <div><span>Tax</span>{money(row.tax, row.currency)}</div>
      <div><span>Lines</span>{count(row.lineCount)}</div>
      <div><span>Imported</span>{date(row.importedAt, true)}</div>
      <div><span>State</span><Badge variant={row.complete ? "success" : "neutral"}>{row.complete ? verified : unverified}</Badge></div>
      <p>{row.complete
        ? `The lines add up to the ${row.matchedAmount === "subtotal" ? "subtotal" : "total"} that Microsoft's list shows for this invoice.`
        : "The lines have not been matched to the amount in Microsoft's list. The comparison cannot rely on them until they are."}</p>
      <h3>Comparison with STYRIMP&apos;s figures</h3>
      <ComparisonSummary number={row.invoiceNumber} preview={comparisons?.[row.invoiceNumber]}
        seen={(number, value) => setResults(current => current[number] === value ? current : { ...current, [number]: value })} />
    </>}
    actions={row => <>
      <a className="ui-button ui-button-outline ui-button-size-default" href={csvPath(row.invoiceNumber, { page: 1 })}
        download>Export CSV</a>
      <a className="ui-button ui-button-default ui-button-size-default" href={invoiceHref(row.invoiceNumber, "lines", {}, kept)}>Open invoice</a>
    </>} />
}
