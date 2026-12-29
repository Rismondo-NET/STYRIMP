import { useMemo, useRef, useState } from "react"
import { ChevronLeft, ChevronRight } from "lucide-react"
import { Button } from "@/components/ui/button"
import { Match, SearchField } from "@/components/ui/search"
import { month, validQuantity } from "@/lib/billing"
import { buildDraftFromCatalog, catalogPage, defaultFilters, offerId, priceKey, selectedTerm, termId, termLabel,
  type CatalogFilters, type LicenseCatalog } from "./catalog"
import type { LicenseSubscriptionSummaryItem } from "@/types/customers"
import type { LicenseBasketDraft } from "./LicenseWorkbench"
import { ProductMark } from "./ProductMark"
import { useOfferPrices, type PreviewPrices } from "./useOfferPrices"

export function CatalogQuantityControl({
  quantity,
  disabled,
  onDecrease,
  onIncrease,
  onChange,
}: {
  quantity: string
  disabled: boolean
  onDecrease: () => void
  onIncrease: () => void
  onChange: (value: string) => void
}) {
  return (
    <div className="license-console-quantity-control">
      <span className="license-console-quantity-label">Seats</span>
      <div className="license-console-quantity-stepper">
        <button type="button" className="license-console-quantity-button" onClick={onDecrease} disabled={disabled} aria-label="Decrease quantity">−</button>
        <input
          className="license-console-quantity-input"
          inputMode="numeric"
          pattern="[0-9]*"
          value={quantity}
          onChange={(event) => onChange(event.target.value)}
          disabled={disabled}
          aria-label="Seat quantity"
        />
        <button type="button" className="license-console-quantity-button" onClick={onIncrease} disabled={disabled} aria-label="Increase quantity">+</button>
      </div>
    </div>
  )
}

type ShopProps = {
  catalog: LicenseCatalog
  subscriptions: LicenseSubscriptionSummaryItem[]
  priceCustomerId?: string | null
  previewPrices?: PreviewPrices
  disabled: boolean
  onAdd: (draft: LicenseBasketDraft) => void
}

export function countryName(market: string) {
  return new Intl.DisplayNames(["en"], { type: "region" }).of(market) ?? market
}

export function LicenseShop({ catalog, subscriptions, priceCustomerId, previewPrices, disabled, onAdd }: ShopProps) {
  const toolbar = useRef<HTMLDivElement>(null)
  const [filters, setFilters] = useState(defaultFilters)
  const [page, setPage] = useState(1)
  const [terms, setTerms] = useState<Record<string, string>>({})
  const [quantities, setQuantities] = useState<Record<string, string>>({})
  const categories = useMemo(() => [...new Set(catalog.items.map(item => item.category))].sort(), [catalog])
  const result = useMemo(() => catalogPage(catalog.items, subscriptions, filters, page), [catalog, subscriptions, filters, page])
  const rows = result.items.map(offer => {
    const id = offerId(offer)
    const term = selectedTerm(offer, terms[id])
    const key = priceKey(offer, term)
    return { offer, id, key, term, quantity: quantities[key] ?? "1" }
  })
  const products = rows.filter(row => !row.offer.trial && row.term.termDuration && row.term.billingPlan).map(row => ({ product: row.key, quantity: Number(row.quantity) }))
  const { label: priceOf } = useOfferPrices(priceCustomerId, products, previewPrices)
  const filtered = Boolean(filters.search || filters.category || filters.trials)

  function update(patch: Partial<CatalogFilters>) {
    setFilters(current => ({ ...current, ...patch }))
    setPage(1)
  }

  function goTo(next: number) {
    setPage(next)
    toolbar.current?.focus({ preventScroll: true })
    toolbar.current?.scrollIntoView({ block: "start" })
  }

  return <>
    <div className="license-catalog-filters" ref={toolbar} tabIndex={-1}>
      <SearchField label="Search catalogue" placeholder="Search licenses" value={filters.search} onChange={search => update({ search })} />
      <select className="ui-input" aria-label="Category" value={filters.category} onChange={event => update({ category: event.target.value })}>
        <option value="">All categories</option>
        {categories.map(category => <option key={category}>{category}</option>)}
      </select>
      <select className="ui-input" aria-label="Sort licenses" value={filters.sort} onChange={event => update({ sort: event.target.value === "name" ? "name" : "recommended" })}>
        <option value="recommended">Recommended first</option><option value="name">Name</option>
      </select>
      <label><input className="customers-switch" type="checkbox" role="switch" checked={filters.trials}
        onChange={event => update({ trials: event.target.checked })} />Show trials</label>
    </div>
    <div className="license-catalog-count">
      <span role="status">{result.total} {result.total === 1 ? "license" : "licenses"} · {countryName(catalog.market)} · {catalog.listMonth && `${month(catalog.listMonth)} (UTC)`}
        {priceCustomerId || previewPrices ? " · Prices excl. VAT" : ""}</span>
      {filtered ? <Button variant="ghost" size="sm" onClick={() => update(defaultFilters)}>Clear filters</Button> : null}
    </div>
    {!result.total ? <div className="empty-panel">
      <p className="empty-panel-title">{filtered ? "No licenses match your filters" : "No licenses available"}</p>
      <p className="empty-panel-copy">{filtered ? "Clear the filters or try a different search." : "This list has no current commercial licenses to show."}</p>
    </div> : <>
      <div key={result.page} className="table-wrap autopilot-table-wrap">
        <table className="ui-table license-console-data-table license-catalog-table" aria-label="License catalogue">
          <thead><tr><th scope="col">Product</th><th scope="col">Term and billing</th><th scope="col">Seats</th><th scope="col">Request</th></tr></thead>
          <tbody>{rows.map(({ offer, id, key, term, quantity }) => {
            const price = offer.trial ? "Free trial" : priceOf(key, Number(quantity))
            const setQuantity = (value: string) => setQuantities(current => ({ ...current, [key]: value.replace(/\D/g, "") }))
            return <tr key={id}>
              <td>
                <div className="license-console-table-product">
                  <ProductMark title={`${offer.title} ${offer.productTitle}`} category={offer.category} />
                  <div>
                    <strong><Match text={offer.title} query={filters.search} /></strong>
                    {!offer.title.toLowerCase().includes(offer.productTitle.toLowerCase()) &&
                      <span className="license-console-muted-copy"><Match text={offer.productTitle} query={filters.search} /></span>}
                    {price && <span className="license-console-muted-copy license-catalog-price">{price}</span>}
                    <details className="license-console-product-details">
                      <summary>{offer.category}</summary>
                      {offer.description && <p><Match text={offer.description} query={filters.search} /></p>}
                      <span className="detail-mono"><Match text={id} query={filters.search} /></span>
                    </details>
                  </div>
                </div>
              </td>
              <td data-label="Term and billing">
                <div className="license-catalog-term">
                  {offer.terms.length > 1 ? <select className="ui-input" aria-label={`Term and billing for ${offer.title}`} value={termId(term)}
                    onChange={event => setTerms({ ...terms, [id]: event.target.value })}>
                    {offer.terms.map(option => <option key={termId(option)} value={termId(option)}>{termLabel(option)}</option>)}
                  </select> : <span>{termLabel(term)}</span>}
                  {price && <span className="license-console-muted-copy">{price}</span>}
                </div>
              </td>
              <td data-label="Seats">
                <CatalogQuantityControl quantity={quantity} disabled={disabled}
                  onDecrease={() => setQuantity(String(Math.max(1, Number(quantity) - 1)))}
                  onIncrease={() => setQuantity(String(Number(quantity) + 1))}
                  onChange={setQuantity} />
              </td>
              <td><Button type="button" variant="outline" size="sm" disabled={disabled || !validQuantity(Number(quantity))}
                onClick={() => onAdd(buildDraftFromCatalog(offer, term, quantity))}>Add to request</Button></td>
            </tr>
          })}</tbody>
        </table>
      </div>
      {result.pages > 1 && <div className="table-pagination-row">
        <span>{result.start + 1}–{result.start + rows.length} of {result.total} licenses</span>
        <div className="table-pagination-actions">
          <Button variant="outline" size="sm" disabled={result.page === 1} aria-label="Previous page" onClick={() => goTo(result.page - 1)}><ChevronLeft aria-hidden="true" /></Button>
          <span>Page {result.page} of {result.pages}</span>
          <Button variant="outline" size="sm" disabled={result.page === result.pages} aria-label="Next page" onClick={() => goTo(result.page + 1)}><ChevronRight aria-hidden="true" /></Button>
        </div>
      </div>}
    </>}
  </>
}
