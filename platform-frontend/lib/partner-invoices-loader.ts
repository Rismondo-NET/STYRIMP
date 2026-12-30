import { loadDirectory } from "@/lib/partner-scope"
import { loadOptionalJson } from "@/lib/overview-loader"
import type { PartnerInvoiceView } from "@/components/billing/PartnerInvoicesPage"
import {
  apiFilters, closedMonths, invoices, lineFilters, validMonth, validNumber,
  type Invoice, type InvoicePage, type InvoiceQuery, type InvoiceSync, type Reconciliation, type UnusualReport,
} from "@/lib/partner-invoices"

export type { InvoiceQuery }

const none = { data: null, error: null }

/** Reads only what the open view shows. Everything comes from the partner administrator routes. */
export async function loadInvoiceView(query: InvoiceQuery): Promise<PartnerInvoiceView> {
  const scope = typeof query.customerId === "string" && query.customerId ? query.customerId : ""
  const kept = scope ? new URLSearchParams({ customerId: scope }).toString() : ""
  const directory = (await loadDirectory()).data ?? []
  if (query.invoice && validNumber(query.invoice)) {
    const number = query.invoice
    const part = query.part === "comparison" ? "comparison" : "lines"
    const filters = lineFilters(query)
    const base = `${invoices}/${encodeURIComponent(number)}`
    const [page, comparison] = await Promise.all([
      loadOptionalJson<InvoicePage>(`${base}?${apiFilters(filters)}`),
      part === "comparison" ? loadOptionalJson<Reconciliation>(base + "/reconciliation") : null,
    ])
    return { view: "invoice", number, part, filters, page, comparison, sync: null, invoices: none, directory, kept }
  }
  const [sync, list] = await Promise.all([loadOptionalJson<InvoiceSync>(invoices + "/sync"), loadOptionalJson<Invoice[]>(invoices)])
  const common = { sync: sync.data, invoices: list, directory, kept }
  if (query.view !== "unusual") return { view: "invoices", ...common }
  const months = closedMonths(list.data ?? [])
  const month = validMonth(query.month) && months.includes(query.month) ? query.month : months[0] ?? null
  const unusual = month ? await loadOptionalJson<UnusualReport>(`${invoices}/unusual?month=${month}`) : none
  return { view: "unusual", months, month, unusual, ...common }
}
