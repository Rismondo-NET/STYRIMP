"use client"

import { useEffect, useRef, useState } from "react"
import { useQuery } from "@tanstack/react-query"
import { useRouter } from "next/navigation"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import Modal from "@/components/ui/modal"
import { Textarea } from "@/components/ui/textarea"
import { useBusy } from "@/lib/busy"
import { viennaDayNumber } from "@/lib/datetime"
import { money, request, validQuantity, type Customer } from "@/lib/billing"
import { postQuotation, quotationInput, quotationPath, type Quotation } from "@/lib/quotations"
import { estimatePdf, previewOptions, type Catalogue, type Option } from "@/lib/estimate-pdf"

type Props = { customer: Pick<Customer, "id" | "name" | "effectiveCurrency">; preview?: boolean }

function label({ name, item, unitPrice }: Option, currency: string) {
  const term = item.termDuration === "P1M" ? "1 month" : item.termDuration === "P1Y" ? "1 year" : "3 years"
  return name + " · " + term + " · " + item.billingPlan + " · " + money(unitPrice, currency) + " each"
}

export function EstimateDialog({ customer, preview, close, draft, saved }: Props & {
  close: () => void; draft?: Quotation; saved?: (q: Quotation) => void
}) {
  const router = useRouter()
  const [lines, setLines] = useState<(Option & { currency: string })[]>(() => draft?.items.map(l => ({ name: l.name, item: l.item, unitPrice: Number(l.unitPrice), currency: draft.currency })) ?? [])
  // A draft is priced again when it is saved, so it follows the billing currency of today.
  const [currency, setCurrency] = useState(customer.effectiveCurrency)
  const [search, setSearch] = useState("")
  const [quantity, setQuantity] = useState("1")
  const [days, setDays] = useState(() => {
    if (!draft || draft.expired) return "14"
    const days = viennaDayNumber(Date.parse(draft.validUntil)) - viennaDayNumber(Date.parse(draft.updatedAt))
    return String(Math.min(30, Math.max(1, days)))
  })
  const [note, setNote] = useState(draft?.note ?? "")
  const [busy, setBusy] = useState(false)
  useBusy(busy)
  const [error, setError] = useState("")
  const alert = useRef<HTMLDivElement>(null)
  useEffect(() => { if (error) alert.current?.focus() }, [error])
  const [selected, setSelected] = useState("")
  const count = Number(quantity)
  const path = "/customers/" + customer.id + "/estimate-options?" + new URLSearchParams({ search, quantity: String(count) })
  const { data, isFetching, isError, error: loadError, refetch } = useQuery({
    queryKey: ["estimate-options", path, !!preview],
    queryFn: async ({ signal }) => {
      if (preview) return previewOptions(search, count)
      await new Promise(resolve => setTimeout(resolve, 300))
      signal.throwIfAborted()
      return request<Catalogue>(path, undefined, signal)
    },
    enabled: validQuantity(count), retry: false, gcTime: 0, refetchOnWindowFocus: false, refetchOnReconnect: false,
  })
  if (draft && data && data.currency !== currency) setCurrency(data.currency)
  const currencyChanged = !draft && !!data && data.currency !== customer.effectiveCurrency
  const choice = selected && data?.options[Number(selected)]
  async function save() {
    if (busy || !lines.length || currencyChanged) return
    if (preview) return setError("Saving quotations is off in preview.")
    setBusy(true)
    setError("")
    try {
      const path = quotationPath(customer.id, true)
      const estimate = quotationInput(lines, Number(days), note, currency)
      const result = await (draft ? postQuotation(path + "/" + draft.id + "/edit", { estimate, updatedAt: draft.updatedAt })
        : postQuotation(path, estimate))
      if (saved) saved(result)
      else router.push("?customerId=" + encodeURIComponent(customer.id) + "&tab=quotations")
    } catch (reason) {
      setError(reason instanceof Error && !(reason instanceof TypeError) ? reason.message : "Reload Quotations to check whether the draft was saved.")
      setBusy(false)
    }
  }
  async function download() {
    if (busy || !lines.length || currencyChanged) return
    if (preview) return setError("PDF downloads are unavailable in preview. Open Billing in the partner console.")
    setBusy(true)
    setError("")
    try {
      const file = await estimatePdf(customer.id, customer.effectiveCurrency, lines, Number(days), note)
      const link = document.createElement("a")
      link.href = URL.createObjectURL(file)
      link.download = "STYRIMP-estimate.pdf"
      link.click()
      setTimeout(() => URL.revokeObjectURL(link.href), 30000)
      close()
    } catch (reason) {
      setError(reason instanceof Error && !(reason instanceof TypeError) ? reason.message : "The download failed. Check your connection and try again.")
    } finally { setBusy(false) }
  }
  return <Modal title={draft ? "Edit " + draft.label : "Create estimate"} description={customer.name + (draft
    ? " · Saving updates all prices and starts a new validity period today." : " · Non-binding prices excluding VAT. No order will be placed.")}
    onClose={close} isBusy={busy} footer={<>
      <Button variant="ghost" disabled={busy} onClick={close}>Cancel</Button>
      {!draft && <Button variant="outline" form="estimate-download" type="submit" disabled={busy || !lines.length || currencyChanged}>Download PDF</Button>}
      <Button form="estimate-download" type="submit" value="save" disabled={busy || !lines.length || currencyChanged}>
        {busy ? "Working…" : draft ? "Save draft" : "Save as quotation"}
      </Button>
    </>}>
    <fieldset className="estimate-fields" disabled={busy}>
      <div className="estimate-search">
        <label>Search products<Input type="search" maxLength={100} value={search} placeholder="Name, product ID or SKU"
          onChange={event => { setSearch(event.target.value); setSelected("") }} /></label>
        <label>Quantity<Input type="number" min={1} max={2147483647} value={quantity}
          onChange={event => { setQuantity(event.target.value); setSelected("") }} /></label>
      </div>
      {!validQuantity(count) ? <p role="alert">Enter a positive whole number up to 2,147,483,647.</p>
        : isFetching ? <p role="status">Loading selling prices…</p>
        : isError ? <div role="alert">{(loadError as { status?: number }).status ? loadError.message : "Prices could not be loaded."}
          <Button variant="outline" onClick={() => void refetch()}>Retry search</Button></div>
        : currencyChanged ? <p role="alert">The billing currency changed. Reload Billing before creating an estimate.</p>
        : data?.options.length ? <>
          <label>Product, term and billing<select className="ui-input" value={selected} onChange={event => setSelected(event.target.value)}>
            <option value="">Choose a product</option>
            {data.options.map((option, i) => <option key={i} value={i}>{label(option, data.currency)} · {option.item.productId}:{option.item.skuId}</option>)}
          </select></label>
          {choice && <p>{label(choice, data.currency)}</p>}
          {data.more && <small>Showing the first 50 results. Refine your search to see other products.</small>}
          <div><Button variant="outline" disabled={!choice || lines.length >= 50} onClick={() => {
            if (choice) { setLines([...lines, { ...choice, currency: data.currency }]); setSelected(""); setError("") }
          }}>Add product</Button></div>
        </> : <p role="status">No priced products found. Change the search or quantity.</p>}
      {draft && currency !== draft.currency && <p role="status">The billing currency is now {currency}. Saving replaces all {draft.currency} prices with the current {currency} prices.</p>}
      <strong aria-live="polite">Estimate lines ({lines.length}/50)</strong>
      {!lines.length && <small>Add a product to continue.</small>}
      {lines.map((line, i) => <div className="estimate-line" key={i}>
        <span>{line.item.quantity} × {label(line, line.currency)}</span>
        <Button size="sm" variant="ghost" aria-label={"Remove " + line.name + ", line " + (i + 1)}
          onClick={() => { setLines(lines.filter((_, n) => n !== i)); setError("") }}>Remove</Button>
      </div>)}
      <form className="estimate-fields" id="estimate-download" onSubmit={event => { event.preventDefault()
        if (draft || ((event.nativeEvent as SubmitEvent).submitter as HTMLButtonElement)?.value === "save") void save()
        else void download() }}>
        <label>Valid for (1–30 days)<Input type="number" min={1} max={30} required value={days} onChange={event => setDays(event.target.value)} /></label>
        <label>Note for the customer (optional)<Textarea maxLength={500} rows={3} value={note} onChange={event => setNote(event.target.value)} />
          <small>{note.length}/500 characters</small></label>
      </form>
    </fieldset>
    {error && <div ref={alert} tabIndex={-1} role="alert" className="notice-banner notice-banner-warning">{error}</div>}
  </Modal>
}

export default function CreateEstimate(props: Props) {
  const [open, setOpen] = useState(false)
  return <>
    <Button onClick={() => setOpen(true)}>Create estimate</Button>
    {open && <EstimateDialog {...props} close={() => setOpen(false)} />}
  </>
}
