import { currentSeats, laterReading, pauseUntil, seatExpiry, seatPath, seenTerm, shownTerm, subscribePause, subscribeSeen, termDayOf, type SeatReport, type TermAnswer } from "@/lib/reducible-seats"
import { useServerNow } from "@/lib/server-clock"
import { readSeats, useReducibleSeats } from "./useReducibleSeats"
import type { useSubscriptionPages } from "./useSubscriptionPages"
import { useEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from "react"
import { RenewalReader, isPlanner, planningIssue, stalePlan } from "@/lib/renewal-planner"
import { Button } from "@/components/ui/button"
import { rowSubjects } from "@/lib/inventory-table"
import { InventoryTable, CopyValue, type Column } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
import { keepInAddress } from "@/lib/address"
import { formatDate, formatDateTime } from "@/lib/datetime"
import { cancellationLabel, renewalFilters, renewalLabel, renewalSort, returnWindowFilter, type ViewFilter } from "@/lib/subscription-dates"
import type { LicenseSubscriptionSummaryItem as Item } from "@/types/customers"
import { DeadlineReminders } from "./DeadlineReminders"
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
  reminderCustomer?: string | null
  preview?: boolean
  seatBase: string | null
  cartReading: ReturnType<typeof useReducibleSeats>
  previewSeats?: (item: Item) => SeatReport
  pages?: ReturnType<typeof useSubscriptionPages>
  userId: string
  matching: Item[]
  rows: Item[]
  status: SubscriptionFilter
  renewal: ViewFilter | ""
  now: number
  /** The server's time when the page's data was read. */
  readAt?: string
  search: string
  onSearch: (value: string) => void
  canRequest: boolean
  orders: string
  onPlan: (item: Item) => void
  empty: ReactNode
  action: (item: Item, subject: string, close?: () => void) => ReactNode
  requestLabel: (item: Item) => string | null
}

// What may be shown now. It moves on by the server's clock when a value expires, also while the page stays open.
function useShownTerm(path: string | null, readAt: string | undefined, stored?: TermAnswer, report?: SeatReport | null, syncedAt?: string,
  termEnd?: string | null) {
  const seen = useSyncExternalStore(subscribeSeen, () => seenTerm(path), () => seenTerm(path))
  const expiries = [stored, seen, report?.endOfTerm].map(term => Date.parse(term?.expiresAt ?? ""))
  const now = useServerNow(readAt, expiries.filter(Number.isFinite))
  return shownTerm(now, stored, seen, report, syncedAt, termDayOf(termEnd))
}

type TermSource = { path: string | null; readAt?: string; stored?: TermAnswer; syncedAt?: string; termEnd?: string | null }

function TermDetails({ item, base, preview, readAt }: { item: Item; base: string | null; preview?: Props["previewSeats"]; readAt?: string }) {
  const read = useReducibleSeats(base, [item])
  const report = base ? read(item) : preview?.(item) ?? null
  return <TermResult report={report} stored={item.endOfTerm} path={base && seatPath(base, item.id)} readAt={readAt} syncedAt={item.lastSeenAt} termEnd={item.termEnd} details preview={!base} />
}

function TermResult({ report: source, stored, path, readAt, syncedAt, termEnd, details, preview }: TermSource & { report?: SeatReport | null; details?: boolean; preview: boolean }) {
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    if (preview || !source) return
    const expires = seatExpiry(source)
    if (!Number.isFinite(expires) || expires <= now) return
    const next = source.windows.reduce((at, window) => {
      const until = Date.parse(window.until) + (source.clockOffset ?? 0)
      return until > now ? Math.min(at, until) : at
    }, expires)
    const timer = setTimeout(() => setNow(Date.now()), Math.max(1, next - Date.now()))
    return () => clearTimeout(timer)
  }, [source, now, preview])
  const report = !preview && source ? currentSeats(source, now) : source
  const shown = useShownTerm(path, readAt, stored, source, syncedAt, termEnd)
  const term = shown ? shown.label : report === undefined ? "Checking end of term…" : report?.notChecked ? "Not checked" : "Unknown"
  const note = shown ? shown.note : report?.readAt ? `Checked ${formatDateTime(report.readAt)}` : ""
  const value = <span role={details ? "status" : undefined} aria-label={details ? "End of term" : undefined}>
    {term}
    {report?.renewalInProgress ? <small>Renewal is in progress. Check again tomorrow.</small>
      : details && (shown || report !== undefined) && term === "Unknown" && <small>Check the end of term in Partner Center.</small>}
    {shown?.state === "extended" && <small>Paid monthly</small>}
    {note && <small>{note}</small>}
  </span>
  return details ? <>
    <div><span>End of term</span>{value}</div>
    <div><span>Returnable seats</span>{report === undefined ? "Checking seats…" : report?.notChecked ? "Not checked" : report?.reported ? report.total : "Unknown"}</div>
  </> : value
}

function StoredTermLine({ stored, path, readAt, syncedAt, termEnd }: TermSource) {
  const term = useShownTerm(path, readAt, stored, undefined, syncedAt, termEnd)
  return term && <small>End of term: {term.label}{term.note && ` · ${term.note}`}</small>
}

function CheckAgain({ retry }: { retry: () => void }) {
  const until = useSyncExternalStore(subscribePause, pauseUntil, () => 0)
  return <>
    <Button type="button" size="sm" variant="outline" disabled={!!until} onClick={retry}>Check again</Button>
    {until > 0 && <> Checks paused until {formatDateTime(new Date(until).toISOString())}.</>}
  </>
}

function PlannerTerm({ reader, item, preview, details, cart, path, readAt }: {
  cart?: SeatReport | null; path: string | null; readAt?: string
  reader: RenewalReader | null; item: Item; preview?: Props["previewSeats"]; details?: boolean
}) {
  const cell = useRef<HTMLSpanElement>(null)
  const [report, setReport] = useState<SeatReport | null>()
  const key = item.id + "#" + item.lastSeenAt
  useEffect(() => {
    if (!reader) return
    const active = reader
    let visible = !!details
    let stop: (() => void) | undefined
    function update() {
      if (!visible || document.hidden) {
        stop?.()
        stop = undefined
      } else if (!stop) stop = active.watch(key, item.id, setReport)
    }
    const observer = new IntersectionObserver(([entry]) => { visible = entry.isIntersecting; update() })
    if (cell.current) observer.observe(cell.current)
    document.addEventListener("visibilitychange", update)
    update()
    return () => {
      observer.disconnect()
      document.removeEventListener("visibilitychange", update)
      stop?.()
    }
  }, [reader, key, item.id, details])
  const result = <TermResult preview={!reader} details={details} stored={item.endOfTerm} path={path} readAt={readAt} syncedAt={item.lastSeenAt}
    termEnd={item.termEnd}
    report={reader ? laterReading(report, cart) : preview?.(item) ?? null} />
  return details ? result : <span ref={cell}>{result}</span>
}

const plannerLayout = { keys: ["name", "renewal", "endOfTerm", "quantity", "previous", "open"], widths: {}, height: 64 }

export function SubscriptionInventory({ staff, reminderCustomer, preview, seatBase, cartReading, previewSeats, pages, userId, matching, rows, status, renewal, now, readAt, search, onSearch, canRequest, empty, action, requestLabel, orders, onPlan }: Props) {
  const planner = isPlanner(staff, renewal)
  const [attempt, setAttempt] = useState(0)
  const sync = rows[0]?.renewalPlan?.syncedAt ?? rows[0]?.lastSeenAt
  const scope = JSON.stringify([seatBase, status, renewal, search, pages?.order.sort, sync, attempt])
  const view = useMemo(() => ({ scope, reader: planner && seatBase ? new RenewalReader((id, signal) =>
    readSeats(seatPath(seatBase, id), id, signal)) : null }), [planner, seatBase, scope])
  const term = (item: Item, details = false) => <PlannerTerm key={view.scope + item.id + item.lastSeenAt} reader={view.reader} item={item} cart={cartReading(item)} preview={previewSeats} details={details}
    path={seatBase && seatPath(seatBase, item.id)} readAt={readAt} />
  const previous = (item: Item) => item.renewalPlan?.seatsLastMonth?.toLocaleString("de-AT") ?? "Not recorded"
  const name = (item: Item) => item.friendlyName || item.skuPartNumber || item.partnerCenterSubscriptionId
  const subject = rowSubjects(rows, name)
  const requestAction = (item: Item, close?: () => void, position?: number) => action(item, subject(item, position), close)
  function planAction(item: Item, close?: () => void, position?: number) {
    const request = item.renewalPlan?.openRequestId
    if (request) return <a className="summary-link" href={orders + (orders.includes("?") ? "&" : "?") + "requestId=" + encodeURIComponent(request)}>View open request</a>
    const reason = planningIssue(item, canRequest, now)
    if (reason) return <span>{reason}</span>
    return <Button type="button" variant="outline" size="sm" aria-label={`Record renewal request for ${subject(item, position)}`} onClick={() => { close?.(); onPlan(item) }}>Record renewal request</Button>
  }
  const counts = pages ? pages.server.page?.counts ?? {} : Object.fromEntries((Object.keys(statuses) as SubscriptionFilter[]).map(key =>
    [key, matching.filter(item => matchesSubscriptionStatus(item.status, key)).length]))
  const columns: Column<Item>[] = [
    { key: "name", label: "Subscription", width: planner ? 222 : 260, min: 180, max: 600, text: name },
    { key: "status", label: "Status", width: 104, min: 90, max: 300, text: statusLabel,
      cell: item => <span data-active={matchesSubscriptionStatus(item.status)}>{statusLabel(item)}</span> },
    { key: "quantity", label: "Seats / units", width: 120, min: 100, max: 300, text: item => item.quantity?.toLocaleString("de-AT"), sort: item => item.quantity },
    { key: "renewal", label: planner ? "Term end date" : "Current term", width: planner ? 150 : 206, min: 140, max: 420, text: renewalLabel, sort: renewalSort,
      cell: item => planner ? formatDate(item.termEnd) : <>{renewalLabel(item)}
        {matchesSubscriptionStatus(item.status) && <small>{cancellationLabel(item, now)}</small>}
        {staff && <StoredTermLine stored={item.endOfTerm} path={seatBase && seatPath(seatBase, item.id)} readAt={readAt} syncedAt={item.lastSeenAt} termEnd={item.termEnd} />}
        {item.status?.trim().toLowerCase() === "not_returned" && <small>Last seen {formatDateTime(item.lastSeenAt)}</small>}
      </> },
    { key: "request", label: "Request", width: 182, min: 130, max: 360, text: requestLabel, cell: (item, position) => requestAction(item, undefined, position) ?? "—" },
    { key: "billing", label: "Billing", width: 110, min: 90, max: 280, text: item => item.billingCycle },
    { key: "term", label: "Term", width: 100, min: 80, max: 280, text: item => item.termDuration },
    { key: "sku", label: "SKU", width: 180, min: 110, max: 420, text: item => item.skuPartNumber },
    { key: "offer", label: "Offer ID", width: 168, min: 100, max: 420, text: item => item.offerId },
    { key: "id", label: "Subscription ID", width: 230, min: 150, max: 480, text: item => item.partnerCenterSubscriptionId },
    { key: "seen", label: "Last seen", width: 170, min: 110, max: 360, text: item => formatDateTime(item.lastSeenAt), sort: item => Date.parse(item.lastSeenAt ?? "") },
  ]
  if (planner) columns.push(
    { key: "endOfTerm", label: "End of term", width: 195, min: 138, max: 420, sortable: false, text: () => null, cell: item => term(item) },
    { key: "previous", label: "Seats last month", width: 150, min: 118, max: 320, sortable: false, text: previous },
    { key: "open", label: "Open request", width: 225, min: 210, max: 420, sortable: false, text: () => null, cell: (item, position) => planAction(item, undefined, position) },
  )
  const layout = planner ? plannerLayout : canRequest ? defaults : { ...defaults, keys: defaults.keys.filter(key => key !== "request") }
  return <>
    {planner && <p className="license-console-muted-copy">Active seats include trials and do not measure usage. Without an explicit cancellation, Microsoft moves eligible subscriptions with auto-renew off to a paid extended term.{" "}
      <CheckAgain retry={() => setAttempt(n => n + 1)} /></p>}
    <InventoryTable key={planner ? "planner" : "list"} selectable={false} noun="subscriptions" label="Customer subscriptions" storageKey={`styrimp:inventory:subscriptions${planner ? "-planner" : canRequest ? "" : "-view"}:${userId}`}
      server={pages?.server} order={pages?.order} total={pages?.server.page?.total}
      rows={rows} columns={!planner && canRequest ? columns : columns.filter(c => c.key !== "request")}
      defaults={layout} search={search} onSearch={onSearch} placeholder="Name, SKU or offer ID"
      category={{ label: "Subscription status", options: statuses, counts, value: status, initial: DEFAULT_SUBSCRIPTION_FILTER,
        change: value => keepInAddress({ status: value === DEFAULT_SUBSCRIPTION_FILTER ? "" : value }) }}
      filters={[{ label: "Term end", options: { "": "All term dates", ...renewalFilters, ...(staff ? returnWindowFilter : {}) }, value: renewal, change: renewal => keepInAddress({ renewal }) }]}
      clear={() => { onSearch(""); keepInAddress({ status: "", renewal: "" }) }} empty={empty}
      identity={item => {
        const copy = item.skuPartNumber || item.offerId || item.partnerCenterSubscriptionId
        return {
          icon: <ProductMark title={[item.friendlyName, item.skuPartNumber, item.offerId].join(" ")} />,
          copy,
          secondary: <>
            {planner && stalePlan(item, now) && <small>Out of date · Last seen {formatDateTime(item.lastSeenAt)}</small>}
            <span id={planner ? `planner-${item.id}` : undefined}><Match text={copy} query={search} /></span>
            {search.trim() && item.skuPartNumber && item.offerId?.toLowerCase().includes(search.trim().toLowerCase()) &&
              <small><Match text={item.offerId} query={search} /></small>}
            {isAzurePlanSubscription(item) && <small>One Azure Plan per customer</small>}
          </>,
        }
      }}
      details={item => <>
        {staff && matchesSubscriptionStatus(item.status) && !isAzurePlanSubscription(item) &&
          (planner ? term(item, true) : <TermDetails key={item.id} item={item} base={seatBase} preview={previewSeats} readAt={readAt} />)}
        {columns.slice(1).filter(column => !["request", "endOfTerm", "open"].includes(column.key)).map(column => {
          const value = column.text(item)
          return <div key={column.key}><span>{column.label}</span>{value || "—"}
            {value && ["sku", "offer", "id"].includes(column.key) && <CopyValue label={column.label} value={value} />}
          </div>
        })}
        {item.autoRenewEnabled === false && matchesSubscriptionStatus(item.status) &&
          <p>Auto-renew is off. Check what happens at term end {staff ? "in Partner Center" : "with your partner"}.</p>}
        {matchesSubscriptionStatus(item.status) && <p>{cancellationLabel(item, now)}</p>}
        {staff && (reminderCustomer || preview) && matchesSubscriptionStatus(item.status) && !item.isUsageBased && !isAzurePlanSubscription(item) &&
          (item.termEnd || item.cancellationAllowedUntilDate) &&
          <DeadlineReminders key={reminderCustomer + ":" + item.id + ":" + item.lastSeenAt} customerId={reminderCustomer} item={item} preview={preview} />}
        {isAzurePlanSubscription(item) && <p>One Azure Plan per customer</p>}
      </>} actions={planner ? planAction : canRequest ? requestAction : undefined} />
  </>
}
