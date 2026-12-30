"use client"

import { useState } from "react"
import { useQuery } from "@tanstack/react-query"
import { FileText } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import { Button } from "@/components/ui/button"
import { formatDate, formatDateTime } from "@/lib/datetime"
import { BillingTabs, type PortalBilling } from "./AzureUsage"

const payments = { Open: "Open", PartPaid: "Part paid", Paid: "Paid", Overpaid: "Overpaid", CreditNote: "Credit note", Cancelled: "Cancelled" }
type Invoice = {
  id: string; version: string; number: string; kind: "Invoice" | "CreditNote"; date: string; due: string
  total: string; open: string; currency: string; payment: keyof typeof payments; timing: string
  disputed: boolean; hasDocument: boolean
}
export type Account = { lastGoodRead: string | null } & (
  { state: "ready"; revision: number; invoices: Invoice[]; balances: Record<string, string> } |
  { state: "unreadable" | "unlinked" | "disabled" | "changed"; message: string }
)

// Keep every decimal digit, including for values beyond the safe range of a JavaScript number.
function amount(value: string, currency: string) {
  const [whole, fraction = ""] = value.split(".")
  return whole.replace(/\B(?=(\d{3})+(?!\d))/g, " ") + "," + fraction.padEnd(2, "0") + " " + currency
}
const kind = (row: Invoice) => row.kind === "Invoice" ? "Invoice" : "Credit note"
const state = (row: Invoice) => payments[row.payment] + (row.timing === "Overdue" ? " · Overdue" : row.timing === "Today" ? " · Due today" : "") + (row.disputed ? " · Disputed" : "")

function Download({ row, path, revision, preview }: { row: Invoice; path: string; revision: number; preview: boolean }) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  async function download() {
    setError("")
    if (preview) return setError("PDF downloads are off in the preview.")
    setBusy(true)
    try {
      const query = new URLSearchParams({ id: row.id, version: row.version, revision: String(revision) })
      const response = await fetch(path + "/document?" + query, { cache: "no-store", redirect: "error" })
      if (!response.ok || response.headers.get("content-type") !== "application/pdf") throw new Error()
      const link = document.createElement("a")
      link.download = (row.kind === "Invoice" ? "invoice-" : "credit-note-") + row.number.replace(/[^A-Za-z0-9-]+/g, "-").slice(0, 80) + ".pdf"
      link.href = URL.createObjectURL(await response.blob())
      link.click()
      setTimeout(() => URL.revokeObjectURL(link.href), 30000)
    } catch { setError("The PDF changed or cannot be read. Reload the invoices.") }
    finally { setBusy(false) }
  }
  return row.hasDocument ? <>
    <Button variant="outline" size="sm" disabled={busy} onClick={download}>{busy ? "Checking PDF..." : "Download PDF"}</Button>
    {error && <p className="field-error-text" role="alert">{error}</p>}
  </> : <>No PDF</>
}

export default function AccountingInvoices({ customerId, admin = false, access, preview }: {
  customerId: string; admin?: boolean; access?: PortalBilling; preview?: Account
}) {
  const path = `/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(customerId)}/accounting`
  const { data, isError, isFetching, refetch } = useQuery({
    queryKey: ["accounting", path, !!preview],
    queryFn: async ({ signal }): Promise<Account> => {
      if (preview) return preview
      const response = await fetch(path + "/invoices", { signal, cache: "no-store" })
      if (!response.ok) throw new Error()
      return response.json()
    },
    retry: false, gcTime: 0, refetchOnWindowFocus: false,
  })
  return <section className="billing-page">
    <h1 className="page-heading">Billing</h1>
    <BillingTabs admin={admin} access={access} tab="customer-invoices" />
    <div className="billing-heading">
      <div>
        <h2>{admin ? "Customer invoices" : "Invoices"}</h2>
        {!isError && data?.lastGoodRead && <p>Last successful read {formatDateTime(data.lastGoodRead)}</p>}
      </div>
      <Button variant="outline" disabled={isFetching} onClick={() => void refetch()}>Refresh invoices</Button>
    </div>
    {isFetching ? <p role="status">Reading invoices...</p> :
      isError || !data ? <p role="alert" className="empty-panel">Invoices cannot be read at the moment. Reload the page.</p> :
      data.state !== "ready" ? <div role="status" className="empty-panel">{data.message}</div> :
      <>
        <p className="autopilot-stats"><strong>Open amount</strong>
          {Object.entries(data.balances).map(([currency, value]) => <span key={currency}>{amount(value, currency)}</span>)}</p>
        <p>Payments on account can make the balance differ from the sum of open amounts on the listed invoices.</p>
        {!data.invoices.length ? <div className="empty-panel">No invoices or credit notes yet. Check again after the next billing date.</div> :
          <SettingsInventory<Invoice> table="customer-invoices" noun="invoices" label="Customer invoices" rows={data.invoices}
            category="Payment" status={row => payments[row.payment]} icon={<FileText size={20} aria-hidden="true" />} secondary={kind}
            columns={[
              { key: "number", label: "Number", width: 175, min: 130, max: 400, text: row => row.number },
              { key: "date", label: "Issue date", width: 125, min: 100, max: 220, text: row => formatDate(row.date), sort: row => row.date },
              { key: "due", label: "Due date", width: 125, min: 100, max: 220, text: row => formatDate(row.due), sort: row => row.due },
              { key: "total", label: "Total", width: 140, min: 105, max: 300, text: row => amount(row.total, row.currency), sortable: false },
              { key: "open", label: "Open amount", width: 150, min: 105, max: 300, text: row => amount(row.open, row.currency), sortable: false },
              { key: "state", label: "State", width: 180, min: 120, max: 320, text: state },
              { key: "pdf", label: "Document", width: 138, min: 120, max: 250, sortable: false, text: row => row.hasDocument ? "PDF" : "No PDF",
                cell: row => <Download path={path} row={row} revision={data.revision} preview={!!preview} /> },
            ]}
            details={row => <>
              <div><span>Kind</span>{kind(row)}</div>
              <div><span>Issue date</span>{formatDate(row.date)}</div>
              <div><span>Due date</span>{formatDate(row.due)}</div>
              <div><span>Total</span>{amount(row.total, row.currency)}</div>
              <div><span>Open amount</span>{amount(row.open, row.currency)}</div>
              <div><span>State</span>{state(row)}</div>
              <div><span>Document</span><Download path={path} row={row} revision={data.revision} preview={!!preview} /></div>
            </>} />}
      </>}
  </section>
}
