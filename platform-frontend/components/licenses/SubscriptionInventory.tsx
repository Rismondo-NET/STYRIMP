import { endOfTermLabel, type SeatReport } from "@/lib/reducible-seats"
import { useReducibleSeats } from "./useReducibleSeats"
import type { useSubscriptionPages } from "./useSubscriptionPages"
import type { ReactNode } from "react"
import { InventoryTable, CopyValue, type Column } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
import { keepInAddress } from "@/lib/address"
import { formatDateTime } from "@/lib/datetime"
import { cancellationLabel, renewalFilters, renewalLabel, renewalSort, type RenewalFilter } from "@/lib/subscription-dates"
import type { LicenseSubscriptionSummaryItem as Item } from "@/types/customers"
import { ProductMark } from "./ProductMark"
import { isAzurePlanSubscription } from "./catalog"
import { DEFAULT_SUBSCRIPTION_FILTER, matchesSubscriptionStatus, subscriptionStatusLabel, type SubscriptionFilter } from "./subscription-status"

const defaults = { keys: ["name", "status", "quantity", "renewal", "request"], widths: {}, height: 56 }
function statusLabel(item: Item) {
  const value = subscriptionStatusLabel(item.status)
  return value.charAt(0).toUpperCase() + value.slice(1)
}

const statuses = { all: "All", active: "Active", suspended: "Suspended", deleted: "Deleted or unlisted" }

type Props = {
  staff: boolean
  seatBase: string | null
  previewSeats?: (item: Item) => SeatReport
  pages?: ReturnType<typeof useSubscriptionPages>
  userId: string
  matching: Item[]
  rows: Item[]
  status: SubscriptionFilter
  renewal: RenewalFilter | ""
  now: number
  search: string
  onSearch: (value: string) => void
  canRequest: boolean
  empty: ReactNode
  action: (item: Item, close?: () => void) => ReactNode
  requestLabel: (item: Item) => string | null
}

function TermDetails({ item, base, preview }: { item: Item; base: string | null; preview?: Props["previewSeats"] }) {
  const read = useReducibleSeats(base, [item])
  const report = base ? read(item) : preview?.(item) ?? null
  if (report === undefined) return <div role="status">Checking the end of term and returnable seats…</div>
  const term = endOfTermLabel(report?.endOfTerm)
  return <>
    <div><span>End of term</span><span role="status" aria-label="End of term">{term}
      {term === "Unknown" && <small>{report?.renewalInProgress ? "Renewal is in progress. Check again tomorrow." : "Check the end of term in Partner Center."}</small>}
      {report?.endOfTerm?.state === "cancel" && <small>After auto-renew is turned off, Microsoft may switch this to a paid extended term within 24 hours.</small>}
      {report?.endOfTerm?.state === "extended" && <small>Billed monthly at about 3% above the monthly rate, or 23% extra if there is no monthly plan.</small>}
      {report?.readAt && <small>Checked {formatDateTime(report.readAt)}</small>}
    </span></div>
    <div><span>Returnable seats</span>{report?.reported ? report.total : "Unknown"}</div>
  </>
}

export function SubscriptionInventory({ staff, seatBase, previewSeats, pages, userId, matching, rows, status, renewal, now, search, onSearch, canRequest, empty, action, requestLabel }: Props) {
  const counts = pages ? pages.server.page?.counts ?? {} : Object.fromEntries((Object.keys(statuses) as SubscriptionFilter[]).map(key =>
    [key, matching.filter(item => matchesSubscriptionStatus(item.status, key)).length]))
  const columns: Column<Item>[] = [
    { key: "name", label: "Subscription", width: 260, min: 180, max: 600, text: item => item.friendlyName || item.skuPartNumber || item.partnerCenterSubscriptionId },
    { key: "status", label: "Status", width: 104, min: 90, max: 300, text: statusLabel,
      cell: item => <span data-active={matchesSubscriptionStatus(item.status)}>{statusLabel(item)}</span> },
    { key: "quantity", label: "Seats / units", width: 120, min: 100, max: 300, text: item => item.quantity?.toLocaleString("de-AT"), sort: item => item.quantity },
    { key: "renewal", label: "Current term", width: 206, min: 140, max: 420, text: renewalLabel, sort: renewalSort,
      cell: item => <>{renewalLabel(item)}
        {matchesSubscriptionStatus(item.status) && <small>{cancellationLabel(item, now)}</small>}
        {item.status?.trim().toLowerCase() === "not_returned" && <small>Last seen {formatDateTime(item.lastSeenAt)}</small>}
      </> },
    { key: "request", label: "Request", width: 182, min: 130, max: 360, text: requestLabel, cell: item => action(item) ?? "—" },
    { key: "billing", label: "Billing", width: 110, min: 90, max: 280, text: item => item.billingCycle },
    { key: "term", label: "Term", width: 100, min: 80, max: 280, text: item => item.termDuration },
    { key: "sku", label: "SKU", width: 180, min: 110, max: 420, text: item => item.skuPartNumber },
    { key: "offer", label: "Offer ID", width: 168, min: 100, max: 420, text: item => item.offerId },
    { key: "id", label: "Subscription ID", width: 230, min: 150, max: 480, text: item => item.partnerCenterSubscriptionId },
    { key: "seen", label: "Last seen", width: 170, min: 110, max: 360, text: item => formatDateTime(item.lastSeenAt), sort: item => Date.parse(item.lastSeenAt ?? "") },
  ]
  return <InventoryTable selectable={false} noun="subscriptions" label="Customer subscriptions" storageKey={`styrimp:inventory:subscriptions${canRequest ? "" : "-view"}:${userId}`}
    server={pages?.server} order={pages?.order} total={pages?.server.page?.total} retainDetail={!!pages && !pages.server.denied}
    rows={rows} columns={canRequest ? columns : columns.filter(c => c.key !== "request")}
    defaults={canRequest ? defaults : { ...defaults, keys: defaults.keys.filter(key => key !== "request") }} search={search} onSearch={onSearch} placeholder="Name, SKU or offer ID"
    category={{ label: "Subscription status", options: statuses, counts, value: status, initial: DEFAULT_SUBSCRIPTION_FILTER,
      change: value => keepInAddress({ status: value === DEFAULT_SUBSCRIPTION_FILTER ? "" : value }) }}
    filters={[{ label: "Term end", options: { "": "All term dates", ...renewalFilters }, value: renewal, change: renewal => keepInAddress({ renewal }) }]}
    clear={() => { onSearch(""); keepInAddress({ status: "", renewal: "" }) }} empty={empty}
    identity={item => {
      const copy = item.skuPartNumber || item.offerId || item.partnerCenterSubscriptionId
      return {
        icon: <ProductMark title={[item.friendlyName, item.skuPartNumber, item.offerId].join(" ")} />,
        copy,
        secondary: <>
          <Match text={copy} query={search} />
          {search.trim() && item.skuPartNumber && item.offerId?.toLowerCase().includes(search.trim().toLowerCase()) &&
            <small><Match text={item.offerId} query={search} /></small>}
          {isAzurePlanSubscription(item) && <small>One Azure Plan per customer</small>}
        </>,
      }
    }}
    details={item => <>
      {staff && matchesSubscriptionStatus(item.status) && !isAzurePlanSubscription(item) &&
        <TermDetails key={item.id} item={item} base={seatBase} preview={previewSeats} />}
      {columns.slice(1).filter(column => column.key !== "request").map(column => {
        const value = column.text(item)
        return <div key={column.key}><span>{column.label}</span>{value || "—"}
          {value && ["sku", "offer", "id"].includes(column.key) && <CopyValue label={column.label} value={value} />}
        </div>
      })}
      {item.autoRenewEnabled === false && matchesSubscriptionStatus(item.status) &&
        <p>Auto-renew is off. Check what happens at term end {staff ? "in Partner Center" : "with your partner"}.</p>}
      {matchesSubscriptionStatus(item.status) && <p>{cancellationLabel(item, now)}</p>}
      {isAzurePlanSubscription(item) && <p>One Azure Plan per customer</p>}
    </>} actions={canRequest ? action : undefined} />
}
