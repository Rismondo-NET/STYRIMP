"use client"

import { useEffect, useRef, useState, useTransition } from "react"
import { useRouter } from "next/navigation"
import { Building2 } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import SettingsNav from "@/components/SettingsNav"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Table, TableWrap } from "@/components/ui/table"
import Modal from "@/components/ui/modal"
import { useBusy } from "@/lib/busy"
import { formatDateTime } from "@/lib/datetime"
import { buildConsoleLinks } from "@/lib/navigation"
import { count, missingLists, month, type Upload, parseMarkup, percent, request, type Customer, type Lists, type Settings } from "@/lib/billing"
import PriceChanges from "./PriceChanges"
import type { Change } from "@/lib/price-list-changes"
import { Country, marketCode } from "./RegionSettings"
import { ADMIN_PREFIX } from "@/lib/navigation"

type Review = { activeId: string; activeFile: string; activeRows: number; warning: string | null }
const months = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"]

function MarkupInput({ value, change, label, placeholder }: { value: string; change: (text: string) => void; label: string; placeholder: string }) {
  return <label><span className="field-label">{label} (%)</span>
    <Input inputMode="decimal" value={value} onChange={event => change(event.target.value)} placeholder={placeholder} />
  </label>
}

type Prices = Pick<Customer, "market" | "markupPercent" | "azureMarkupPercent">

/** The form sends the values it started from. This key starts it again as soon as they are different. */
export const pricesKey = (prices: Partial<Prices>) => [prices.market, prices.markupPercent, prices.azureMarkupPercent].join(":")

/** Country and markup of one customer. The caller sends them, so it can show its own progress. */
export function CustomerPriceForm({ customer, settings, save, close, leave, busy, error }: {
  customer: Customer; settings: Settings; save: (values: Prices, submit: () => Promise<unknown>) => void; close?: () => void; leave?: () => void; busy: boolean
  /** Why the last save failed, shown at the form. */
  error?: string
}) {
  const [azure, setAzure] = useState(customer.azureMarkupPercent?.toLocaleString("de-AT", { useGrouping: false }) ?? "")
  const [market, setMarket] = useState(customer.market ?? "")
  const [markup, setMarkup] = useState(customer.markupPercent?.toLocaleString("de-AT", { useGrouping: false }) ?? "")
  const [problem, setProblem] = useState("")
  // An error belongs to this visit. Reopening the customer starts clean.
  const left = useRef(leave)
  useEffect(() => () => left.current?.(), [])
  return <form className="customer-prices" onSubmit={event => {
    event.preventDefault()
    setProblem("")
    let values: Prices
    try { values = { market: market.trim() ? marketCode(settings, market) : null, markupPercent: parseMarkup(markup), azureMarkupPercent: parseMarkup(azure) } }
    catch (error) { setProblem((error as Error).message); return }
    const original: Prices = { market: customer.market, markupPercent: customer.markupPercent, azureMarkupPercent: customer.azureMarkupPercent ?? null }
    save(values, () => request("/customers/" + customer.id, { ...values, original }))
  }}>
    <fieldset className="billing-row" disabled={busy}>
      <Country settings={settings} value={market} onChange={setMarket} optional />
      <MarkupInput label="License markup" value={markup} change={setMarkup} placeholder={`Default (${percent(settings.markupPercent)})`} />
      <MarkupInput label="Azure markup" value={azure} change={setAzure} placeholder={settings.azureMarkupPercent == null ? "Same as licenses" : `Default (${percent(settings.azureMarkupPercent)})`} />
      <Button>Save prices</Button>
      {close && <Button type="button" variant="ghost" onClick={close}>Cancel</Button>}
    </fieldset>
    {problem || error ? <p className="field-error-text" role="alert">{problem || error}</p>
      : <p className="field-helper-text">Leave a field empty to use the default. 0 % means no markup.</p>}
  </form>
}

function useBillingAction(preview?: boolean) {
  const router = useRouter()
  const [saving, setBusy] = useState(false)
  const [refreshing, startRefresh] = useTransition()
  const busy = saving || refreshing
  useBusy(busy)
  const [message, setMessage] = useState("")
  const [error, setError] = useState("")
  // The error of a form belongs to that form, not to the page.
  const [formError, setFormError] = useState("")

  async function run(action: () => Promise<void>, atForm = false) {
    setBusy(true)
    setError("")
    setFormError("")
    setMessage("")
    try { await action() }
    catch (e) { (atForm ? setFormError : setError)((e as Error).message) }
    finally { setBusy(false) }
  }
  function save(action: () => Promise<unknown>, text: string, onSaved?: () => void, atForm = false) {
    return run(async () => {
      if (!preview) await action()
      onSaved?.()
      setMessage(preview ? "Preview only. No settings were changed." : text)
      startRefresh(() => router.refresh())
    }, atForm)
  }
  const notice = <>
    {message && <p className="notice-banner notice-banner-success" role="status">{message}</p>}
    {error && <p className="notice-banner notice-banner-error" role="alert">{error}</p>}
  </>
  return { busy, run, save, notice, formError }
}

function DefaultMarkupForm({ settings, busy, save }: { settings: Settings; busy: boolean; save: (submit: () => Promise<unknown>) => void }) {
  const [azure, setAzure] = useState(settings.azureMarkupPercent?.toLocaleString("de-AT", { useGrouping: false }) ?? "")
  const [markup, setMarkup] = useState(settings.markupPercent?.toLocaleString("de-AT", { useGrouping: false }) ?? "")
  return <form className="billing-row" onSubmit={event => {
    event.preventDefault()
    save(async () => request("/markup", { markupPercent: parseMarkup(markup), azureMarkupPercent: parseMarkup(azure),
      original: { markupPercent: settings.markupPercent, azureMarkupPercent: settings.azureMarkupPercent ?? null } }))
  }}>
    <MarkupInput value={markup} change={setMarkup} label="License markup" placeholder="Not set" />
    <MarkupInput value={azure} change={setAzure} label="Azure markup" placeholder="Same as licenses" />
    <Button disabled={busy}>Save markup</Button>
    <span className="billing-note">0–1000 %. Leave Azure blank to use each customer’s license markup.</span>
  </form>
}

export function CustomerPricing({ settings, customers, preview }: { settings: Settings; customers: Customer[]; preview?: boolean }) {
  const [submittedCustomer, setSubmittedCustomer] = useState<string>()
  const pricing = (c: Customer) => c.market || c.markupPercent != null || c.azureMarkupPercent != null ? "Overrides" : "Defaults"
  const country = (c: Customer) => settings.countries[c.effectiveMarket] ?? c.effectiveMarket
  const licenses = (c: Customer) => percent(c.effectiveMarkup) + (c.markupPercent == null ? " (default)" : "")
  const azure = (c: Customer) => percent(c.effectiveAzureMarkup ?? null) + (c.azureMarkupPercent != null ? ""
    : settings.azureMarkupPercent == null ? " (same as licenses)" : " (default)")
  const page = (customerId: string) => buildConsoleLinks({ variant: "admin", roles: [], customerId, preview }).customer
  const { busy, save, notice, formError } = useBillingAction(preview)
  return <section className="billing-page">
    <h1 className="page-heading">Markup and customers</h1>
    <SettingsNav active="customerPricing" preview={preview} />
    {notice}
    <DefaultMarkupForm key={pricesKey({ markupPercent: settings.markupPercent, azureMarkupPercent: settings.azureMarkupPercent })} settings={settings} busy={busy}
      save={submit => { setSubmittedCustomer(undefined); void save(submit, "Default markup saved.") }} />
    <h2>Customer pricing</h2>
    {!customers.length ? <div className="empty-panel">Add a customer to set a country or markup override.</div> :
      <SettingsInventory table="pricing" noun="customers" label="Customer pricing" rows={customers}
        category="Pricing source" status={pricing} busy={busy} icon={<Building2 size={20} aria-hidden="true" />}
        secondary={pricing} keys={["customer", "country", "currency", "licenses", "azure"]}
        columns={[
          { key: "customer", label: "Customer", width: 230, min: 145, max: 440, text: c => c.name },
          { key: "country", label: "Country", width: 180, min: 110, max: 320, text: c => country(c) + (c.market ? "" : " (default)") },
          { key: "currency", label: "Currency", width: 142, min: 100, max: 220, text: c => c.effectiveCurrency },
          { key: "licenses", label: "License markup", width: 190, min: 130, max: 320, text: licenses, sort: c => c.effectiveMarkup },
          { key: "azure", label: "Azure markup", width: 220, min: 130, max: 340, text: azure, sort: c => c.effectiveAzureMarkup },
          { key: "licenseBilling", label: "License billing", width: 175, min: 115, max: 300, text: c => c.enabled ? "Permitted" : "Hidden" },
          { key: "azureBilling", label: "Azure billing", width: 170, min: 115, max: 300, text: c => c.azureEnabled ? "Permitted" : "Hidden" },
          { key: "store", label: "Prices in store", width: 170, min: 115, max: 300, text: c => c.showPrices ? "Shown" : "Hidden" },
        ]}
        details={(c, close) => <>
          <a className="summary-link" href={page(c.id)} aria-label={`Open customer ${c.name}`}>Open customer</a>
          <p>{country(c)} · {c.effectiveCurrency}</p>
          <p>License billing · {c.enabled ? "Permitted" : "Hidden"}</p>
          <p>Azure billing · {c.azureEnabled ? "Permitted" : "Hidden"}</p>
          <p>Prices in store · {c.showPrices ? "Shown" : "Hidden"}</p>
          <h3>Edit prices</h3>
          <CustomerPriceForm key={pricesKey(c)} customer={c} settings={settings} busy={busy} close={close} leave={() => setSubmittedCustomer(undefined)}
            error={submittedCustomer === c.id ? formError : ""}
            save={(_, submit) => {
              setSubmittedCustomer(c.id)
              void save(submit, `Prices saved for ${c.name}.`, close, true)
            }} />
        </>} />}
  </section>
}

export function PriceLists({ settings, lists, preview, changes }: { settings: Settings; lists: Lists; preview?: boolean; changes?: Change[] }) {
  const router = useRouter()
  const { busy, run, save, notice } = useBillingAction(preview)
  const [market, setMarket] = useState(settings.market)
  const [listMonth, setListMonth] = useState(settings.month.slice(0, 7))
  const [comparison, setComparison] = useState<Upload>()
  const [review, setReview] = useState<(Review & { list: Upload }) | null>(null)
  const [file, setFile] = useState<File>()
  const trigger = useRef<HTMLElement | null>(null)
  // The button is disabled while the review loads, so the dialog cannot return the focus itself.
  useEffect(() => { if (!review) trigger.current?.focus() }, [review])
  const pending = lists.uploads.some(x => x.status === "pending")
  useEffect(() => {
    if (!pending || preview) return
    const handle = window.setInterval(() => router.refresh(), 3500)
    return () => window.clearInterval(handle)
  }, [pending, preview, router])

  function reviewList(list: Upload, button: HTMLElement) {
    trigger.current = button
    return run(async () => {
      const current = lists.uploads.find(item => item.active && item.market === list.market && item.month === list.month)
      const details = preview ? {
        activeId: current?.id ?? "", activeFile: current?.fileName ?? "", activeRows: current?.rowCount ?? 0, warning: list.userErrorReason,
      } : await request<Review>(`/lists/${list.id}/review`)
      setReview({ ...details, list })
    })
  }

  const missing = missingLists(lists)
  return <section className="billing-page">
    <h1 className="page-heading">Price lists</h1>
    <SettingsNav active="priceLists" preview={preview} />
    <a className="summary-link" href={preview ? "/preview/admin-billing?tab=usage" : `${ADMIN_PREFIX}/billing?tab=usage`}>Manage Azure sync in Billing</a>
    {notice}
    {missing && <p className="notice-banner notice-banner-warning">Upload the {month(lists.month)} list for {missing}. Prices are on request until these currencies are available.</p>}
    <h2>Lists by country · {month(lists.month)}</h2>
    <TableWrap><Table aria-label="Active price lists">
      <thead><tr><th>Country</th><th>Latest list</th><th>Available currencies</th><th className="billing-number">Rows</th><th className="billing-number">Age</th><th>Current month</th><th>Actions</th></tr></thead>
      <tbody>{lists.countries.map(({ market: country, current, list, available }) => <tr key={country}>
        <td>{settings.countries[country]} ({country})</td><td data-label="Latest list">{list ? month(list.month) : "No list"}</td><td data-label="Available currencies">{available.join(", ") || "—"}</td>
        <td data-label="Rows" className="billing-number">{list ? count(list.rowCount) : "—"}</td>
        <td data-label="Age" className="billing-number">{list ? `${count(Math.floor((Date.parse(lists.asOf) - Date.parse(list.uploadedAt)) / 86400000))} days` : "—"}</td>
        <td data-label="Current month">{current ? "Present" : "Missing"}</td>
        <td data-label="Actions">{list && <Button variant="outline" size="sm" onClick={() => setComparison(list)}>Compare lists</Button>}</td></tr>)}</tbody>
    </Table></TableWrap>
    <form className="billing-form" onSubmit={event => {
      event.preventDefault()
      if (!file) return
      void save(() => request(`/uploads?market=${marketCode(settings, market)}&month=${listMonth}`, file), "File received. Check the import status below.")
    }}>
      <h2>Upload a price list</h2>
      <p>Export the New Commerce license-based list from Partner Center for one country. A list with fewer than half the rows or missing currencies needs confirmation before it replaces that month’s list.</p>
      <fieldset className="billing-row" disabled={busy}>
        <Country settings={settings} value={market} onChange={setMarket} />
        <label><span className="field-label">List month</span>
          <select className="ui-input" value={listMonth.slice(5)} onChange={e => setListMonth(listMonth.slice(0, 5) + e.target.value)}>
            {months.map((label, index) => <option key={label} value={String(index + 1).padStart(2, "0")}>{label}</option>)}
          </select>
        </label>
        <label><span className="field-label">Year</span>
          <select className="ui-input" value={listMonth.slice(0, 4)} onChange={e => setListMonth(e.target.value + listMonth.slice(4))}>
            {Array.from({ length: 16 }, (_, index) => Number(settings.month.slice(0, 4)) + 5 - index)
              .map(year => <option key={year}>{year}</option>)}
          </select>
        </label>
        <label><span className="field-label">CSV or ZIP</span><Input type="file" accept=".csv,.zip" required onChange={e => setFile(e.target.files?.[0])} /></label>
        <Button>{busy ? "Uploading list…" : "Upload list"}</Button>
      </fieldset>
      <p className="billing-note">96 MB maximum · One UTF-8 CSV · 256 MB expanded · 750 000 rows</p>
    </form>
    {comparison && <Modal className="price-comparison" dismissible title="Offer changes"
      description={`${comparison.market} · ${month(comparison.month)} compared with the previous active list`}
      onClose={() => setComparison(undefined)} footer={<Button variant="outline" onClick={() => setComparison(undefined)}>Close comparison</Button>}>
      <PriceChanges id={comparison.id} preview={changes} />
    </Modal>}
    {review && <Modal className="price-comparison" title={review.list.userErrorReason ? "Replace price list" : "Restore price list"}
      description={`${review.list.market} · ${month(review.list.month)}`} onClose={() => setReview(null)} isBusy={busy}
      footer={<>
        <Button variant="ghost" disabled={busy} onClick={() => setReview(null)}>Cancel</Button>
        <Button disabled={busy} onClick={() => {
          setReview(null)
          void save(() => request(`/lists/${review.list.id}/activate`, { activeId: review.activeId }),
            `Price list activated for ${review.list.market} · ${month(review.list.month)}.`)
        }}>{review.list.userErrorReason ? "Replace list" : "Restore list"}</Button>
      </>}>
      {review.warning && <p role="alert" className="notice-banner notice-banner-warning">{review.warning}</p>}
      <p>Replace {review.activeFile} ({count(review.activeRows)} rows) with {review.list.fileName} ({count(review.list.rowCount)} rows), received {formatDateTime(review.list.uploadedAt)}?</p>
      <p>Estimates and store prices for this country and month will use the selected list.</p>
      <PriceChanges id={review.list.id} against={review.activeId} preview={changes} />
    </Modal>}
    <h2>Recent imports</h2>
    {!lists.uploads.length ? <div className="empty-panel">No price lists yet. Upload the first list above.</div> :
      <TableWrap><Table aria-label="Recent imports">
        <thead><tr><th>File</th><th>Country</th><th>Month</th><th>Received</th><th className="billing-number">Rows read</th><th>Status</th><th>Actions</th></tr></thead>
        <tbody>{lists.uploads.map(x => <tr key={x.id}><td>{x.fileName}</td><td data-label="Country">{x.market}</td><td data-label="Month">{month(x.month)}</td><td data-label="Received">{formatDateTime(x.uploadedAt)}</td>
          <td data-label="Rows read" className="billing-number">{count(x.rowCount)}</td>
          <td data-label="Status">{x.active ? "Active" : x.status === "pending" ? "Importing…" : x.status === "failed" ? "Failed" : x.userErrorReason ? "Needs review" : "Replaced"}
            {x.userErrorReason && <small role="alert">{x.userErrorReason}</small>}</td>
          <td data-label="Actions">{x.active && <Button size="sm" variant="outline" onClick={() => setComparison(x)}>Compare lists</Button>}{!x.active && x.status === "completed" &&
            <Button size="sm" variant="outline" disabled={busy} onClick={event => void reviewList(x, event.currentTarget)}>
              {x.userErrorReason ? "Review list" : "Restore list"}
            </Button>}</td></tr>)}</tbody>
      </Table></TableWrap>}
  </section>
}
