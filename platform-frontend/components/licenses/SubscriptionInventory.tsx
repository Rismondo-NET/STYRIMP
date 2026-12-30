import type { useSubscriptionPages } from "./useSubscriptionPages"
import type { ReactNode } from "react"
import { InventoryTable, CopyValue, type Column } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
import { keepInAddress } from "@/lib/address"
import { formatDateTime } from "@/lib/datetime"
import { cancellationLabel, renewalFilters, renewalLabel, renewalSort, returnWindowFilter, type ViewFilter } from "@/lib/subscription-dates"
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
  pages?: ReturnType<typeof useSubscriptionPages>
  userId: string
  matching: Item[]
  rows: Item[]
  status: SubscriptionFilter
  renewal: ViewFilter | ""
  /** Partner console: the list can be limited to subscriptions whose return window is open. */
  returnWindows?: boolean
  /** The list of return windows is too old to say whether a deadline lies ahead. */
  syncNeeded?: boolean
  now: number
  search: string
  onSearch: (value: string) => void
  canRequest: boolean
  empty: ReactNode
  action: (item: Item, close?: () => void) => ReactNode
  requestLabel: (item: Item) => string | null
}

export function SubscriptionInventory({ pages, userId, matching, rows, status, renewal, returnWindows, syncNeeded, now, search, onSearch, canRequest, empty, action, requestLabel }: Props) {
  const counts = pages ? pages.server.page?.counts ?? {} : Object.fromEntries((Object.keys(statuses) as SubscriptionFilter[]).map(key =>
    [key, matching.filter(item => matchesSubscriptionStatus(item.status, key)).length]))
  const columns: Column<Item>[] = [
    { key: "name", label: "Subscription", width: 260, min: 180, max: 600, text: item => item.friendlyName || item.skuPartNumber || item.partnerCenterSubscriptionId },
    { key: "status", label: "Status", width: 104, min: 90, max: 300, text: statusLabel,
      cell: item => <span data-active={matchesSubscriptionStatus(item.status)}>{statusLabel(item)}</span> },
    { key: "quantity", label: "Seats / units", width: 120, min: 100, max: 300, text: item => item.quantity?.toLocaleString("de-AT"), sort: item => item.quantity },
    { key: "renewal", label: "Renewal", width: 206, min: 140, max: 420, text: renewalLabel, sort: renewalSort,
      cell: item => <>{renewalLabel(item)}
        {matchesSubscriptionStatus(item.status) && <small>{cancellationLabel(item, now, syncNeeded)}</small>}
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
    filters={[{ label: "Renewal or end", options: { "": "All renewal dates", ...renewalFilters, ...(returnWindows ? returnWindowFilter : {}) }, value: renewal, change: renewal => keepInAddress({ renewal }) }]}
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
      {columns.slice(1).filter(column => column.key !== "request").map(column => {
        const value = column.text(item)
        return <div key={column.key}><span>{column.label}</span>{value || "—"}
          {value && ["sku", "offer", "id"].includes(column.key) && <CopyValue label={column.label} value={value} />}
        </div>
      })}
      {matchesSubscriptionStatus(item.status) && <p>{cancellationLabel(item, now, syncNeeded)}</p>}
      {isAzurePlanSubscription(item) && <p>One Azure Plan per customer</p>}
    </>} actions={canRequest ? action : undefined} />
}
