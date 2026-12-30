"use client"

import { OverlayGuard } from "@/components/ui/overlay-guard"
import { useRef, useState } from "react"
import { keepPreviousData, useQuery } from "@tanstack/react-query"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Table, TableWrap } from "@/components/ui/table"
import { count, cycle, request } from "@/lib/billing"
import { formatDate } from "@/lib/datetime"
import { amount, comparisonPath, kinds, previewComparison, type Change, type Comparison, type Filters } from "@/lib/price-list-changes"

function ChangeTable({ items }: { items: Change[] }) {
  return <TableWrap><Table aria-label="Offer changes">
    <thead><tr><th>Product and SKU</th><th>Terms</th><th>Change</th><th className="billing-number">Old cost</th><th className="billing-number">New cost</th><th className="billing-number">Difference</th><th className="billing-number">Old ERP</th><th className="billing-number">New ERP</th></tr></thead>
    <tbody>{items.map(({ offer, productTitle, skuTitle, kind, oldCost, newCost, difference, percent, oldErp, newErp }) =>
      <tr key={JSON.stringify(offer)}>
        <td>{productTitle} · {skuTitle}<small>{offer.productId} / {offer.skuId}</small></td>
        <td data-label="Terms">{offer.termDuration || "Unknown"} · {cycle(offer.billingPlan)}
          <small>{offer.segment || "No segment"} · {offer.currency}</small>
          {(offer.tierMin !== null || offer.tierMax !== null) && <small>Seats {count(offer.tierMin ?? 1)}–{offer.tierMax === null ? "∞" : count(offer.tierMax)}</small>}
        </td>
        <td data-label="Change">{kinds[kind]}</td>
        <td data-label="Old cost" className="billing-number">{amount(oldCost)}</td>
        <td data-label="New cost" className="billing-number">{amount(newCost)}</td>
        <td data-label="Difference" className="billing-number">{amount(difference, true)}
          {percent !== null && <small>{amount(percent, true)} %</small>}</td>
        <td data-label="Old ERP" className="billing-number">{amount(oldErp)}</td>
        <td data-label="New ERP" className="billing-number">{amount(newErp)}</td>
      </tr>)}</tbody>
  </Table></TableWrap>
}

export default function PriceChanges({ id, against, preview }: { id: string; against?: string; preview?: Change[] }) {
  const [expanded, setExpanded] = useState(!against)
  const [search, setSearch] = useState("")
  const searchField = useRef<HTMLInputElement>(null)
  const [filters, setFilters] = useState<Filters>({ against, kind: "", search: "", page: 1 })
  const path = comparisonPath(id, filters)
  const { data, error, isError, isFetching, refetch } = useQuery({
    queryKey: ["price-list-changes", path, !!preview],
    queryFn: ({ signal }) => preview ? previewComparison(id, preview, filters) : request<Comparison>(path, undefined, signal),
    placeholderData: keepPreviousData, retry: false, gcTime: 0, refetchOnWindowFocus: false,
    // A new active list must not replace the baseline while the dialog is open.
    refetchOnReconnect: false,
  })
  if (isError && !isFetching) return <div role="alert" className="billing-row">
    <span>{(error as { status?: number }).status === 503 && error.message
      ? error.message : "Could not load offer changes. Try again or reopen the list."}</span>
    <Button variant="outline" onClick={() => void refetch()}>Retry comparison</Button>
  </div>
  if (!data) return <p role="status">Comparing price lists…</p>
  if (!data.comparable) return <p role="status">Nothing to compare. There is no earlier active list for this country.</p>
  const { totals, total, page, pageSize, items, against: baseline } = data
  const pages = Math.ceil(total / pageSize)
  function apply(values: Partial<Filters>) {
    setFilters({ ...filters, against: baseline, page: 1, ...values })
  }
  return <>
    {/* The filters only narrow the list. */}
    <OverlayGuard dirty={false} />
    <p className="billing-note">{formatDate(data.oldDate)} → {formatDate(data.newDate)} · Whole-term partner costs, excl. VAT</p>
    <p role="status">{count(totals.added)} added · {count(totals.removed)} removed · {count(totals.repriced)} repriced · {count(totals.ambiguous)} cannot be compared</p>
    {totals.ambiguous > 0 && <p className="billing-note">Conflicting prices apply to the same dates. Check the original export for these offers.</p>}
    {against && <Button variant="outline" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>{expanded ? "Hide changes" : "View changes"}</Button>}
    {expanded && <>
      <form className="billing-row" onSubmit={event => { event.preventDefault(); apply({ search }) }}>
        <label><span className="field-label">Product or SKU</span><Input ref={searchField} type="search" value={search} onChange={event => setSearch(event.target.value)} /></label>
        <label><span className="field-label">Change type</span>
          <select className="ui-input" value={filters.kind} onChange={event => apply({ kind: event.target.value, search })}>
            <option value="">All changes</option>
            {Object.entries(kinds).map(([key, label]) => <option key={key} value={key}>{label}</option>)}
          </select>
        </label>
        <Button variant="outline">Search offers</Button>
        {(filters.search || filters.kind) && <Button type="button" variant="ghost" onClick={() => { setSearch(""); apply({ kind: "", search: "" }); searchField.current?.focus() }}>Clear filters</Button>}
      </form>
      {total > 0 ? <>
        <div className="billing-row">
          <span role="status">{count(total)} results · Page {count(page)} of {count(pages)}</span>
          {pages > 1 && <>
            <Button variant="outline" aria-disabled={page === 1} onClick={() => { if (page > 1) apply({ page: page - 1 }) }}>Previous page</Button>
            <Button variant="outline" aria-disabled={page === pages} onClick={() => { if (page < pages) apply({ page: page + 1 }) }}>Next page</Button>
          </>}
        </div>
        {isFetching ? <p role="status">Loading offer changes…</p> : <ChangeTable items={items} />}
      </> : isFetching ? <p role="status">Loading offer changes…</p> : <p className="empty-panel" role="status">{filters.kind || filters.search ? "No changes match. Clear the filters to see all offers." : "The offers and prices are identical on these dates."}</p>}
    </>}
  </>
}
