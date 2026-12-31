import { useCallback, useEffect, useMemo, useRef, useState, type Dispatch, type SetStateAction } from "react"
import { Star } from "lucide-react"
import { InventoryBody } from "@/components/inventory/InventoryBody"
import { rowSubjects } from "@/lib/inventory-table"
import { TableWrap } from "@/components/ui/table"
import { Button } from "@/components/ui/button"
import { Match, SearchField } from "@/components/ui/search"
import { currentPrices, month, offerPriceLabel, offerPricePath, schedulePrices, validQuantity, type Quote } from "@/lib/billing"
import { buildDraftFromCatalog, catalogResults, catalogSelections, pageSize, defaultFilters, offerId, termId, termLabel,
  type CatalogFilters, type CatalogOffer, type LicenseCatalog } from "./catalog"
import type { OwnershipItem } from "./catalog"
import type { LicenseBasketDraft } from "./LicenseWorkbench"
import { ProductMark } from "./ProductMark"
import { failureMessage, favouriteKey } from "./favourites"
import { UnavailableFavourites } from "./UnavailableFavourites"
import type { Favourites } from "./useFavourites"
import type { PreviewPrices } from "./useOfferPrices"

export function CatalogQuantityControl({
  subject,
  quantity,
  disabled,
  onDecrease,
  onIncrease,
  onChange,
}: {
  subject: string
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
        <button type="button" className="license-console-quantity-button" onClick={onDecrease} disabled={disabled} aria-label={`Decrease quantity for ${subject}`}>−</button>
        <input
          className="license-console-quantity-input"
          inputMode="numeric"
          pattern="[0-9]*"
          value={quantity}
          onChange={(event) => onChange(event.target.value)}
          disabled={disabled}
          aria-label={`Seat quantity for ${subject}`}
        />
        <button type="button" className="license-console-quantity-button" onClick={onIncrease} disabled={disabled} aria-label={`Increase quantity for ${subject}`}>+</button>
      </div>
    </div>
  )
}

type ShopProps = {
  canRequest: boolean
  catalog: LicenseCatalog
  subscriptions: OwnershipItem[]
  priceCustomerId?: string | null
  previewPrices?: PreviewPrices
  disabled: boolean
  onAdd: (draft: LicenseBasketDraft) => void
  /** Without it the shop shows no stars and no Favourites filter. */
  favourites?: Favourites
}

export function countryName(market: string) {
  return new Intl.DisplayNames(["en"], { type: "region" }).of(market) ?? market
}

export function LicenseShop({ canRequest, catalog, subscriptions, priceCustomerId, previewPrices, disabled, onAdd, favourites }: ShopProps) {
  const end = useRef<HTMLDivElement>(null)
  const [filters, setFilters] = useState(defaultFilters)
  const [batches, setBatches] = useState(1)
  const favouriteSwitch = useRef<HTMLInputElement>(null)
  const [announcement, setAnnouncement] = useState("")
  // The same sentence twice in a row is only read again when the line is emptied in between.
  const announce = useCallback((message: string) => {
    setAnnouncement("")
    window.setTimeout(() => setAnnouncement(message), 60)
  }, [])
  const [terms, setTerms] = useState<Record<string, string>>({})
  const [quantities, setQuantities] = useState<Record<string, string>>({})
  const categories = useMemo(() => [...new Set(catalog.items.map(item => item.category))].sort(), [catalog])
  const ready = favourites?.status === "ready"
  const marked = favourites?.keys
  // In the Favourites view an offer taken off the list stays until the filters change, so its star keeps its place for keyboards and undo.
  const [kept, setKept] = useState<{ scope: string | null; keys: ReadonlySet<string> }>()
  const keptKeys = kept?.scope === favourites?.scope ? kept?.keys : undefined
  const effective = useMemo(() => ready ? filters : { ...filters, favourites: false }, [ready, filters])
  const shown = useMemo(() => !keptKeys?.size ? marked : new Set([...marked ?? [], ...keptKeys]), [marked, keptKeys])
  const results = useMemo(() => catalogResults(catalog.items, subscriptions, effective, shown), [catalog, subscriptions, effective, shown])
  const favouriteCount = useMemo(() => marked ? catalog.items.filter(offer => marked.has(offerId(offer))).length : 0, [catalog, marked])
  const loaded = Math.min(batches * pageSize, results.length)
  useEffect(() => {
    const marker = end.current
    if (!marker || loaded >= results.length) return
    const cart = document.getElementById("request-cart")
    const observe = () => {
      observer.unobserve(marker)
      observer.observe(marker)
    }
    // Scrolling the cart out of view ends the wait too.
    let left = false
    const scrolled = () => {
      if (!cart || cart.getBoundingClientRect().top < innerHeight) return
      left = true
      window.removeEventListener("scroll", scrolled)
      observe()
    }
    const observer = new IntersectionObserver(entries => {
      if (!entries.some(entry => entry.isIntersecting)) return
      // A jump to the cart below the list crosses this marker. Wait until
      // focus leaves the cart so new rows cannot push it out of view.
      if (!left && cart?.contains(document.activeElement) && getComputedStyle(cart).position === "static" && cart.getBoundingClientRect().top < innerHeight) {
        cart.addEventListener("focusout", observe, { once: true })
        window.addEventListener("scroll", scrolled, { passive: true })
        return
      }
      observer.disconnect()
      setBatches(batches + 1)
    }, { rootMargin: "300px" })
    observer.observe(marker)
    return () => {
      observer.disconnect()
      cart?.removeEventListener("focusout", observe)
      window.removeEventListener("scroll", scrolled)
    }
  }, [batches, loaded, results])
  const filtered = Boolean(filters.search || filters.category || filters.trials || effective.favourites)

  function update(patch: Partial<CatalogFilters>) {
    setFilters(current => ({ ...current, ...patch }))
    setBatches(1)
    setKept(undefined)
  }

  function toggleFavourite(offer: CatalogOffer) {
    if (!favourites) return
    if (effective.favourites) setKept(current => ({ scope: favourites.scope, keys: new Set([...current?.scope === favourites.scope ? current.keys : [], offerId(offer)]) }))
    favourites.toggle({ productId: offer.productId, skuId: offer.skuId })
  }
  const failed = favourites?.failure
  const failedTitle = failed ? catalog.items.find(offer => favouriteKey(offer) === favouriteKey(failed.ref))?.title ?? "this license" : ""

  return <>
    <div className="license-catalog-filters">
      <SearchField label="Search catalogue" placeholder="Search licenses" value={filters.search} onChange={search => update({ search })} />
      <select className="ui-input" aria-label="Category" value={filters.category} onChange={event => update({ category: event.target.value })}>
        <option value="">All categories</option>
        {categories.map(category => <option key={category}>{category}</option>)}
      </select>
      <select className="ui-input" aria-label="Sort licenses" value={filters.sort} onChange={event => update({ sort: event.target.value === "name" ? "name" : "recommended" })}>
        <option value="recommended">Recommended first</option><option value="name">Name</option>
      </select>
      <div className="license-catalog-switches">
        <label><input className="customers-switch" type="checkbox" role="switch" checked={filters.trials}
          onChange={event => update({ trials: event.target.checked })} />Show trials</label>
        {ready && <label><input ref={favouriteSwitch} className="customers-switch" type="checkbox" role="switch" checked={filters.favourites}
          onChange={event => update({ favourites: event.target.checked })} />Favourites ({favouriteCount})</label>}
      </div>
    </div>
    {favourites?.status === "failed" && <p className="license-favourite-notice" role="status">
      Could not load your favourites, so the stars are hidden. The catalogue still works.{" "}
      <Button variant="ghost" size="sm" onClick={favourites.retry}>Retry favourites</Button>
    </p>}
    {failed && <p className="license-favourite-notice" role="alert">
      {failureMessage(failedTitle, failed.favourite, failed.message)}{" "}
      <Button variant="ghost" size="sm" onClick={favourites?.dismissFailure}>Dismiss</Button>
    </p>}
    {ready && favourites && <UnavailableFavourites items={favourites.unavailable} remove={favourites.removeUnavailable}
      announce={announce} fallback={() => favouriteSwitch.current?.focus()} />}
    <span className="sr-only" role="status">{announcement}</span>
    <div className="license-catalog-count">
      <span role="status">{results.length} {results.length === 1 ? "license" : "licenses"} · {countryName(catalog.market)} · {catalog.listMonth && `${month(catalog.listMonth)} (UTC)`}
        {priceCustomerId || previewPrices ? " · Prices excl. VAT" : ""}</span>
      {filtered ? <Button variant="ghost" size="sm" onClick={() => update(defaultFilters)}>Clear filters</Button> : null}
    </div>
    {!results.length ? <div className="empty-panel">
      {effective.favourites && !favouriteCount ? <>
        <p className="empty-panel-title">No favourites yet</p>
        <p className="empty-panel-copy">Select the star next to a license to keep it here. Your favourites are saved for this customer and follow you to every device.</p>
      </> : <>
        <p className="empty-panel-title">{filtered ? "No licenses match your filters" : "No licenses available"}</p>
        <p className="empty-panel-copy">{filtered ? "Clear the filters or try a different search." : "This list has no current commercial licenses to show."}</p>
      </>}
    </div> : <>
      <TableWrap className="autopilot-table-wrap">
        <table className="ui-table license-console-data-table license-catalog-table" aria-label="License catalogue" aria-rowcount={results.length + 1}>
          <thead><tr aria-rowindex={1}><th scope="col">Product</th><th scope="col">Term and billing</th>{canRequest && <><th scope="col">Seats</th><th scope="col">Request</th></>}</tr></thead>
          <CatalogRows items={results} loaded={loaded} search={filters.search} terms={terms} setTerms={setTerms}
            quantities={quantities} setQuantities={setQuantities} canRequest={canRequest} disabled={disabled}
            priceCustomerId={priceCustomerId} previewPrices={previewPrices} onAdd={onAdd}
            favourites={ready ? { marked: marked!, toggle: toggleFavourite } : undefined} />
        </table>
      </TableWrap>
      <div ref={end} role="status" className="table-secondary-text">
        {loaded} of {results.length} licenses{loaded === results.length && " · End of results"}
      </div>
    </>}
  </>
}

function FavouriteStar({ offer, subject, on, onToggle }: { offer: CatalogOffer; subject: string; on: boolean; onToggle: (offer: CatalogOffer) => void }) {
  return <button type="button" className="license-favourite" aria-pressed={on} aria-label={`Add ${subject} to favourites`} onClick={() => onToggle(offer)}>
    <Star aria-hidden="true" />
  </button>
}

// Page requests stay mounted independently of the visible rows. Scrolling back
// or editing one quantity must not fetch every previously loaded page again.
function PriceBatch({ path, index, setQuotes }: {
  path: string; index: number; setQuotes: Dispatch<SetStateAction<Quote[]>>
}) {
  useEffect(() => schedulePrices(path, prices => setQuotes(current => {
    const next = current.slice()
    next[index] = { path, prices }
    return next
  })), [path, index, setQuotes])
  return null
}

type Choices = Record<string, string>
function CatalogRows({ items, loaded, search, terms, setTerms, quantities, setQuantities, canRequest, disabled, priceCustomerId, previewPrices, onAdd, favourites }:
  Omit<ShopProps, "catalog" | "subscriptions" | "favourites"> & {
    favourites?: { marked: ReadonlySet<string>; toggle: (offer: CatalogOffer) => void }
    items: LicenseCatalog["items"]; loaded: number; search: string; terms: Choices; quantities: Choices
    setTerms: Dispatch<SetStateAction<Choices>>; setQuantities: Dispatch<SetStateAction<Choices>>
  }) {
  const [quotes, setQuotes] = useState<Quote[]>([])
  const [expanded, setExpanded] = useState<Record<string, boolean>>({})
  const subjectOf = useMemo(() => rowSubjects(items, offer => offer.title), [items])
  const pages = useMemo(() => Array.from({ length: Math.ceil(loaded / pageSize) }, (_, index) => {
    const { rows, products } = catalogSelections(items, index, terms, quantities)
    return { rows, path: previewPrices ? null : offerPricePath(priceCustomerId, products), preview: previewPrices?.(products) }
  }), [items, loaded, terms, quantities, previewPrices, priceCustomerId])
  const rows = useMemo(() => pages.flatMap(page => page.rows), [pages])
  return <>
    {pages.map(({ path }, index) => path && <PriceBatch key={index} path={path} index={index} setQuotes={setQuotes} />)}
    <InventoryBody rows={rows} bounded height={80} span={canRequest ? 4 : 2}>{({ offer, id, key, term, quantity }, index) => {
      const subject = subjectOf(offer, index + 2)
      const page = Math.floor(index / pageSize)
      const { path, preview } = pages[page]
      const prices = preview ?? (currentPrices(quotes[page], path))
      const price = offer.trial ? "Free trial" : prices === undefined || !validQuantity(Number(quantity))
        ? null : offerPriceLabel(prices, key, Number(quantity))
      const setQuantity = (value: string) => setQuantities(current => ({ ...current, [key]: value.replace(/\D/g, "") }))
      return <tr key={id} aria-rowindex={index + 2}>
        <td>
          <div className="license-console-table-product">
            <ProductMark title={`${offer.title} ${offer.productTitle}`} category={offer.category} />
            <div>
              <strong><Match text={offer.title} query={search} /></strong>
              {!offer.title.toLowerCase().includes(offer.productTitle.toLowerCase()) &&
                <span className="license-console-muted-copy"><Match text={offer.productTitle} query={search} /></span>}
              {price && <span className="license-console-muted-copy license-catalog-price">{price}</span>}
              <details className="license-console-product-details" open={!!expanded[id]} onToggle={event => {
                const open = event.currentTarget.open
                setExpanded(current => !!current[id] === open ? current : { ...current, [id]: open })
              }}>
                <summary>{offer.category}</summary>
                {offer.description && <p><Match text={offer.description} query={search} /></p>}
                <span className="detail-mono"><Match text={id} query={search} /></span>
              </details>
            </div>
            {favourites && <FavouriteStar offer={offer} subject={subject} on={favourites.marked.has(id)} onToggle={favourites.toggle} />}
          </div>
        </td>
        <td data-label="Term and billing">
          <div className="license-catalog-term">
            {offer.terms.length > 1 ? <select className="ui-input" aria-label={`Term and billing for ${subject}`} value={termId(term)}
              onChange={event => setTerms(current => ({ ...current, [id]: event.target.value }))}>
              {offer.terms.map(option => <option key={termId(option)} value={termId(option)}>{termLabel(option)}</option>)}
            </select> : <span>{termLabel(term)}</span>}
            {price && <span className="license-console-muted-copy">{price}</span>}
          </div>
        </td>
        {canRequest && <><td data-label="Seats">
          <CatalogQuantityControl subject={subject} quantity={quantity} disabled={disabled}
            onDecrease={() => setQuantity(String(Math.max(1, Number(quantity) - 1)))}
            onIncrease={() => setQuantity(String(Number(quantity) + 1))}
            onChange={setQuantity} />
        </td>
        <td><Button type="button" variant="outline" size="sm" disabled={disabled || !validQuantity(Number(quantity))}
          aria-label={`Add to request ${subject}`} onClick={() => onAdd(buildDraftFromCatalog(offer, term, quantity))}>Add to request</Button></td></>}
      </tr>
    }}</InventoryBody>
  </>
}
