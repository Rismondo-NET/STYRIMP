"use client"

import { useSubscriptionPages } from "./useSubscriptionPages"
import type { SubscriptionSender } from "./subscription-lookup"
import InventoryUpdate from "@/components/InventoryUpdate"
import { reductionSize, seatNotice, type SeatReport } from "@/lib/reducible-seats"
import { useReducibleSeats } from "./useReducibleSeats"
import { useLicenseCatalog } from "./liveCatalog"
import { favouritesPath, liveFavourites, type FavouriteTransport } from "./favourites"
import { useFavourites } from "./useFavourites"
import { CatalogQuantityControl, countryName, LicenseShop } from "./LicenseShop"
import { EmptyCard } from "./EmptyCard"
import { SeatComparison, type PreviewComparison } from "./SeatComparison"
import { SubscriptionInventory } from "./SubscriptionInventory"
import { ProductMark } from "./ProductMark"
import AssignedSeatsFields from "./AssignedSeatsFields"
import { assignedUnknown, belowAssignedWarning, isSeatReduction, readSeatFields, withoutSeatFields, type SeatFields } from "@/lib/assigned-seats"
import { changeNotice, matchesRenewal, matchesReturnWindow, renewalFilters, returnWindowFilter, returnWindowView, type ViewFilter } from "@/lib/subscription-dates"
import { useServerNow } from "@/lib/server-clock"
import { formatDateTime } from "@/lib/datetime"
import { Tabs } from "@/components/ui/tabs"
import { draftKeys, dropLegacyDrafts, readDrafts, saveDrafts } from "./draft-storage"
import { validQuantity } from "@/lib/billing"
import { cartLinePrice, cartSummary, seatSelection, type SeatPrices } from "@/lib/request-prices"
import { useOfferPrices, useSeatPrices, type PreviewPrices } from "./useOfferPrices"
import { useBusy } from "@/lib/busy"
import { buildLinks } from "@/lib/navigation"
import { useEffect, useMemo, useRef, useState, type ReactNode, useSyncExternalStore } from "react"
import { usePathname, useRouter, useSearchParams } from "next/navigation"
import { Button } from "@/components/ui/button"
import { Skeleton } from "@/components/ui/skeleton"
import { ChevronDown, ShoppingCart } from "lucide-react"
import { cn } from "@/lib/utils"
import type { LicenseSubscriptionSummaryItem } from "@/types/customers"
import { draftPriceKey, offerId, type LicenseCatalog } from "./catalog"
import { DEFAULT_SUBSCRIPTION_FILTER, isDeletedStatus, isHistoricalStatus, matchesSubscriptionStatus, exportPath, subscriptionChanges } from "./subscription-status"
import { ADMIN_PREFIX } from "@/lib/navigation"
import { rememberOpener, returnFocus } from "@/lib/opener"
import { DraftChanged, RenewalChoice } from "./RenewalChoice"
import { isPlanner, planningIssue } from "@/lib/renewal-planner"
import { draftChanges, draftSeen, renewalChoice, renewalDay, renewalPromise, seenAfterEdit, type DraftSeen } from "@/lib/renewal-requests"

type CommerceMode = "view_only" | "approval_required" | "self_service"
type NoticeTone = "success" | "info" | "error"
type TabKey = "shop" | "subscriptions"
export type BasketLineKind = "existing_subscription_change" | "new_product_request" | "new_subscription_request" | "new_azure_request"

export type LicenseBasketDraft = SeatFields & {
  id: string
  source: "subscription" | "catalog"
  lineKind: BasketLineKind
  title: string
  subtitle: string
  actionType: string
  partnerCenterSubscriptionId: string
  requestedQuantity: string
  requestedSeatDelta: string
  targetOfferId: string
  targetSkuId: string
  productTitle?: string
  category?: string
  termDuration?: string
  billingPlan?: string
  targetAzureSubscriptionName: string
  confirmationNote: string
  sourceStatus: string
  usageBased?: boolean
  /** The person's own choice. Without one, fewer seats go to the renewal and everything else happens now. */
  timing?: "now" | "renewal"
  /** What the person saw when they last touched the draft. A refresh that changes it asks them again. */
  seen?: DraftSeen
  /** Set when the draft is submitted: the request is for the renewal on this date (YYYY-MM-DD). */
  atRenewal?: boolean
  renewalDate?: string
}

export type SubmitBasketResult = {
  submittedDraftIds: string[]
}

const noSubscriptions: LicenseSubscriptionSummaryItem[] = []

type LicenseWorkbenchProps = {
  audience: "admin" | "customer"
  tenantId: string
  commerceMode: string
  subscriptions?: LicenseSubscriptionSummaryItem[]
  previewComparison?: PreviewComparison
  previewSender?: SubscriptionSender
  canManageActions: boolean
  userId: string
  lastSyncAt?: string | null
  exportCustomerId?: string
  syncEnabled?: boolean
  preview?: boolean
  previewTime?: number
  azureHref?: string
  isLoading?: boolean
  isSubmitting?: boolean
  notice?: { tone: NoticeTone; message: string } | null
  error?: string | null
  headerActions?: ReactNode
  onSubmitBasket?: (drafts: LicenseBasketDraft[]) => Promise<SubmitBasketResult>
  initialDrafts?: LicenseBasketDraft[]
  moduleDisabled?: boolean
  moduleDisabledMessage?: React.ReactNode
  catalogCustomerId?: string | null
  priceCustomerId?: string | null
  previewCatalog?: LicenseCatalog | null
  previewFavourites?: FavouriteTransport
  previewSeats?: (item: LicenseSubscriptionSummaryItem) => SeatReport
  previewPrices?: PreviewPrices
  onRetryPreview?: () => void
  shopNotice?: ReactNode
}

function normalize(value?: string | null) {
  return (value || "").trim().toLowerCase()
}

function resolveCommerceMode(value?: string | null): CommerceMode {
  const normalized = normalize(value)
  if (normalized === "self_service") return "self_service"
  if (normalized === "approval_required") return "approval_required"
  return "view_only"
}

export function formatNumber(value?: number | null) {
  if (value === null || value === undefined) return "—"
  return new Intl.NumberFormat("de-AT").format(value)
}

function isSuspendedStatus(status?: string | null) {
  return normalize(status) === "suspended"
}

function isDraftQuantityEditable(draft: LicenseBasketDraft) {
  if (draft.lineKind === "existing_subscription_change") {
    return normalize(draft.actionType) === "change_quantity"
  }

  return draft.lineKind !== "new_azure_request"
}

function subscriptionSubtitle(item: LicenseSubscriptionSummaryItem) {
  return `${item.isUsageBased ? "Billed by use" : `${formatNumber(item.quantity)} seats`} • ${item.billingCycle || item.termDuration || "Current subscription"}`
}

function buildDraftFromSubscription(item: LicenseSubscriptionSummaryItem): LicenseBasketDraft {
  const draft: LicenseBasketDraft = {
    id: `subscription-${item.id}`,
    source: "subscription",
    lineKind: "existing_subscription_change",
    title: item.friendlyName || item.skuPartNumber || item.partnerCenterSubscriptionId,
    subtitle: subscriptionSubtitle(item),
    actionType: isSuspendedStatus(item.status) ? "reactivate" : item.isUsageBased ? "suspend" : "change_quantity",
    partnerCenterSubscriptionId: item.partnerCenterSubscriptionId,
    requestedQuantity: item.quantity?.toString() || "",
    requestedSeatDelta: "",
    targetOfferId: item.offerId || "",
    targetSkuId: item.skuPartNumber || "",
    targetAzureSubscriptionName: "",
    confirmationNote: "",
    sourceStatus: item.status || "active",
    usageBased: item.isUsageBased,
  }
  return { ...draft, seen: draftSeen(draft, item) }
}

function DraftMark({ draft }: { draft: LicenseBasketDraft }) {
  return <ProductMark title={[draft.title, draft.productTitle, draft.targetSkuId].join(" ")} category={draft.category} />
}

function LicenseWorkbenchSkeleton({ activeTab }: { activeTab: TabKey }) {
  return (
    <div className="table-wrap autopilot-table-wrap" aria-busy="true" aria-label="Loading license data">
      <table className="ui-table license-console-data-table" aria-hidden="true">
        <tbody>
          {Array.from({ length: activeTab === "shop" ? 6 : 4 }).map((_, index) => (
            <tr key={index}>
              <td><Skeleton className="license-console-skeleton-title" /><Skeleton className="license-console-skeleton-line short" /></td>
              <td><Skeleton className="license-console-skeleton-line short" /></td>
              <td><Skeleton className="license-console-skeleton-line short" /></td>
              <td><Skeleton className="license-console-skeleton-line short" /></td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}

type DraftPrice = { unit: string | null; total: string | null }

type CartSummary = { totals: string[]; warning: string | null; loading: boolean; additions: boolean }

function CartTotal({ summary }: { summary: CartSummary | null }) {
  if (!summary) return null
  return <div className="license-cart-total" aria-live="polite">
    {summary.warning && <p><strong>{summary.warning}</strong></p>}
    {summary.loading ? <span>Updating prices...</span> : summary.totals.length > 0 && <>
      <span>Estimated total, excl. VAT</span>
      <div>{summary.totals.map(total => <strong key={total}>{total}</strong>)}</div>
      {summary.additions && <p>Added seats use today’s list price for the new seat count. The running term may have a different price.</p>}
    </>}
  </div>
}

const changeLabels: Record<string, string> = {
  change_quantity: "Seat change", suspend: "Suspension", reactivate: "Reactivation", cancel: "Cancellation",
}

function ChangeOptions({ draft }: { draft: LicenseBasketDraft }) {
  return subscriptionChanges(draft.sourceStatus, draft.usageBased).map(action => <option value={action} key={action}>{changeLabels[action]}</option>)
}

function BasketEditor({ draft, item, audience, changes, price, timing, isSubmitting, onUpdate, onConfirm, onRemove, renewalOnly, now }: {
  now: number
  renewalOnly?: boolean
  draft: LicenseBasketDraft
  item?: LicenseSubscriptionSummaryItem
  changes?: string[]
  onConfirm?: (draftId: string) => void
  audience: "admin" | "customer"
  price: DraftPrice
  timing: string | null
  isSubmitting: boolean
  onUpdate: (draftId: string, patch: Partial<LicenseBasketDraft>) => void
  onRemove?: (draftId: string) => void
}) {
  const quantityEditable = isDraftQuantityEditable(draft)
  const quantity = draft.requestedQuantity
  const parsedQuantity = Number.parseInt(quantity, 10)
  const safeQuantity = Number.isFinite(parsedQuantity) ? parsedQuantity : 1

  return (
    <article className="license-console-editor-card">
      <div className="license-console-editor-header">
        <div className="license-console-editor-summary">
          <DraftMark draft={draft} />
          <div>
            <h4>{draft.title}</h4>
            <p>{item ? subscriptionSubtitle(item) : draft.subtitle}</p>
            {price.unit && <p>{price.unit}</p>}
          </div>
        </div>
        {onRemove && <Button type="button" variant="ghost" size="sm" onClick={() => onRemove(draft.id)} disabled={isSubmitting}>Remove request</Button>}
      </div>

      {onConfirm && <DraftChanged changes={changes} disabled={isSubmitting} onConfirm={() => onConfirm(draft.id)} />}
      {timing && <p className="license-console-muted-copy">{timing}</p>}
      <div className={cn("license-console-form-grid", !(quantityEditable && draft.lineKind === "existing_subscription_change") && "license-draft-simple-fields")}>
        {quantityEditable ? <label>
          <span className="field-label">Seats</span>
          <CatalogQuantityControl subject={draft.title} quantity={quantity} disabled={isSubmitting}
            onDecrease={() => onUpdate(draft.id, { requestedQuantity: String(Math.max(1, safeQuantity - 1)) })}
            onIncrease={() => onUpdate(draft.id, { requestedQuantity: String(safeQuantity + 1) })}
            onChange={(value) => onUpdate(draft.id, { requestedQuantity: value.replace(/[^0-9]/g, "") })} />
          {price.total && <span className="license-draft-amount">{price.total}</span>}
        </label> : null}
        {draft.lineKind === "existing_subscription_change" ? (
          <label>
            <span className="field-label">Change type</span>
            <select className="ui-input" value={draft.actionType} onChange={(event) => onUpdate(draft.id, { actionType: event.target.value })} disabled={isSubmitting}>
              {renewalOnly ? <>
                {item?.renewalRequest?.possible && (item.quantity ?? 0) > 1 && <option value="change_quantity">Seat reduction</option>}
                <option value="cancel">Cancellation</option>
              </> : <ChangeOptions draft={draft} />}
            </select>
          </label>
        ) : null}

        {!renewalOnly && draft.source === "subscription" && <div className="license-console-span-full">
          <RenewalChoice audience={audience} draft={draft} item={item} disabled={isSubmitting} onChange={choice => onUpdate(draft.id, { timing: choice })} />
        </div>}

        {audience === "admin" && draft.source === "subscription" &&
          <SeatEntry draft={draft} item={item} now={now} disabled={isSubmitting} onUpdate={onUpdate} />}

        {normalize(draft.actionType) === "azure_subscription_create" ? (
          <label className="license-console-span-full">
            <span className="field-label">Azure subscription name</span>
            <input className="ui-input" value={draft.targetAzureSubscriptionName} onChange={(event) => onUpdate(draft.id, { targetAzureSubscriptionName: event.target.value })} disabled={isSubmitting} />
          </label>
        ) : null}

        <label className="license-console-span-full">
          <span className="field-label">Request notes</span>
          <textarea
            className="ui-input license-console-textarea"
            rows={2}
            value={draft.confirmationNote}
            onChange={(event) => onUpdate(draft.id, { confirmationNote: event.target.value })}
            disabled={isSubmitting}
            placeholder="Add approval, timing, or rollout context for this request."
          />
        </label>
      </div>
    </article>
  )
}

// Only staff are asked, and only for fewer seats. Anything else leaves the request without a reading.
function withoutOtherReadings(draft: LicenseBasketDraft, admin: boolean, item?: LicenseSubscriptionSummaryItem): LicenseBasketDraft {
  return admin && isSeatReduction(draft.actionType, draft.requestedQuantity, item?.quantity) ? draft : withoutSeatFields(draft)
}

function SeatEntry({ draft, item, now, disabled, onUpdate }: {
  draft: LicenseBasketDraft; item?: LicenseSubscriptionSummaryItem; now: number; disabled: boolean
  onUpdate: (draftId: string, patch: Partial<LicenseBasketDraft>) => void
}) {
  if (!isSeatReduction(draft.actionType, draft.requestedQuantity, item?.quantity)) return null
  const reading = readSeatFields(draft, now).reading
  return <div className="license-console-span-full">
    <AssignedSeatsFields value={draft} now={now} disabled={disabled} subscriptionId={item?.partnerCenterSubscriptionId} onChange={patch => onUpdate(draft.id, patch)} />
    <p className="license-console-muted-copy" role="status">Purchased seats {formatNumber(item?.quantity)} · Requested total {formatNumber(Number(draft.requestedQuantity))} · {
      reading ? `Assigned seats ${formatNumber(reading.assignedSeats)}, entered by staff` : assignedUnknown}</p>
    {reading && Number(draft.requestedQuantity) < reading.assignedSeats && <p role="alert">{belowAssignedWarning}</p>}
  </div>
}

function RequestReviewDialog({ children, isSubmitting, onClose }: { children: ReactNode; isSubmitting: boolean; onClose: () => void }) {
  const dialogRef = useRef<HTMLDialogElement>(null)
  useEffect(() => {
    const opener = rememberOpener()
    const dialog = dialogRef.current
    dialog?.showModal()
    return () => {
      dialog?.close()
      // The review button is disabled once the cart is empty.
      returnFocus(opener, document.getElementById("request-cart"))
    }
  }, [])
  return <dialog ref={dialogRef} className="modal-card license-review-dialog" aria-labelledby="license-review-title"
    onCancel={(event) => { event.preventDefault(); if (!isSubmitting) onClose() }}
    onKeyDown={(event) => {
      if (event.key !== "Tab") return
      const controls = Array.from(event.currentTarget.querySelectorAll<HTMLElement>('button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), a[href]')).filter((control) => control.getClientRects().length > 0)
      const first = controls[0]
      const last = controls[controls.length - 1]
      if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last?.focus() }
      else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first?.focus() }
    }}>
    {children}
  </dialog>
}

function CartLine({ draft, item, audience, changes, price, timing, isSubmitting, onUpdate, onConfirm, onRemove }: {
  draft: LicenseBasketDraft
  item?: LicenseSubscriptionSummaryItem
  changes?: string[]
  onConfirm: (draftId: string) => void
  audience: "admin" | "customer"
  price: DraftPrice
  timing: string | null
  isSubmitting: boolean
  onUpdate: (draftId: string, patch: Partial<LicenseBasketDraft>) => void
  onRemove: (draftId: string) => void
}) {
  const quantity = draft.requestedQuantity
  const parsed = Number.parseInt(quantity, 10)
  const safeQuantity = Number.isFinite(parsed) ? parsed : 1
  return <article className="license-cart-line" aria-label={draft.title}>
    <div className="license-cart-product">
      <DraftMark draft={draft} />
      <div>
        <strong>{draft.title}</strong>
        {draft.termDuration && <span className="license-console-muted-copy">{draft.subtitle}</span>}
        {price.unit && <span className="license-console-muted-copy">{price.unit}</span>}
      </div>
      <Button variant="ghost" size="sm" onClick={() => onRemove(draft.id)} disabled={isSubmitting} aria-label={`Remove ${draft.title}`}>×</Button>
    </div>
    {draft.lineKind === "existing_subscription_change" ? <label>
      <span className="sr-only">Change type for {draft.title}</span>
      <select className="ui-input" value={draft.actionType} disabled={isSubmitting} onChange={(event) => onUpdate(draft.id, { actionType: event.target.value })}>
        <ChangeOptions draft={draft} />
      </select>
    </label> : null}
    {isDraftQuantityEditable(draft) ? <div className="license-cart-quantity"><CatalogQuantityControl subject={`${draft.title} in the cart`} quantity={quantity} disabled={isSubmitting}
      onDecrease={() => onUpdate(draft.id, { requestedQuantity: String(Math.max(1, safeQuantity - 1)) })}
      onIncrease={() => onUpdate(draft.id, { requestedQuantity: String(safeQuantity + 1) })}
      onChange={(value) => onUpdate(draft.id, { requestedQuantity: value.replace(/[^0-9]/g, "") })} />{price.total && <span className="license-draft-amount">{price.total}</span>}</div> : null}
    <DraftChanged changes={changes} disabled={isSubmitting} onConfirm={() => onConfirm(draft.id)} />
    {draft.source === "subscription" && <RenewalChoice audience={audience} draft={draft} item={item} disabled={isSubmitting} onChange={choice => onUpdate(draft.id, { timing: choice })} />}
    {timing && <p className="license-console-muted-copy">{timing}</p>}
  </article>
}

const subscribeNothing = () => () => {}

export default function LicenseWorkbench({
  audience,
  tenantId,
  commerceMode,
  subscriptions = noSubscriptions,
  previewSender,
  previewComparison,
  canManageActions,
  lastSyncAt,
  userId,
  exportCustomerId,
  syncEnabled,
  preview,
  previewTime,
  azureHref,
  isLoading,
  isSubmitting,
  notice,
  error,
  headerActions,
  onSubmitBasket,
  initialDrafts,
  moduleDisabled,
  moduleDisabledMessage,
  catalogCustomerId,
  priceCustomerId,
  previewCatalog,
  previewFavourites,
  previewSeats,
  previewPrices,
  onRetryPreview,
  shopNotice,
}: LicenseWorkbenchProps) {
  const router = useRouter()
  const pathname = usePathname()
  const searchParams = useSearchParams()

  const mode = resolveCommerceMode(commerceMode)
  useBusy(Boolean(isSubmitting))
  const links = buildLinks({ variant: audience, customerId: exportCustomerId, roles: [], preview })
  const live = useLicenseCatalog(audience, catalogCustomerId)
  const catalog = catalogCustomerId ? live.catalog : previewCatalog
  const favouriteTransport = useMemo(() => catalogCustomerId ? liveFavourites(favouritesPath(audience, catalogCustomerId)) : previewFavourites ?? null,
    [audience, catalogCustomerId, previewFavourites])
  const favourites = useFavourites(catalogCustomerId ? `${audience}:${catalogCustomerId}` : previewFavourites ? "preview" : null, favouriteTransport)
  const offers = catalog?.items
  const [comparing, setComparing] = useState(false)
  const activeTab: TabKey = normalize(searchParams.get("tab")) === "subscriptions" ? "subscriptions" : "shop"

  const status = searchParams.get("status")
  const subscriptionFilter = status === "suspended" || status === "deleted" || status === "all" ? status : DEFAULT_SUBSCRIPTION_FILTER
  const filter = searchParams.get("renewal")
  // The return window filter is for partner staff only.
  const renewal = filter && (Object.hasOwn(renewalFilters, filter) || audience === "admin" && Object.hasOwn(returnWindowFilter, filter)) ? filter as ViewFilter : ""
  const [subscriptionSearch, setSubscriptionSearch] = useState("")
  const [drafts, setDrafts] = useState<LicenseBasketDraft[]>(initialDrafts || [])
  // False on the server and during hydration, where browser storage must not change the first render.
  const inBrowser = useSyncExternalStore(subscribeNothing, () => true, () => false)
  const [loadedKeys, setLoadedKeys] = useState<ReturnType<typeof draftKeys>>()
  const isHydrated = loadedKeys !== undefined
  const [isReviewOpen, setIsReviewOpen] = useState(false)
  const [plan, setPlan] = useState<LicenseBasketDraft>()
  const planner = activeTab === "subscriptions" && isPlanner(audience === "admin", renewal)
  if (plan && !planner) setPlan(undefined)
  const [localNotice, setLocalNotice] = useState<{ tone: NoticeTone; message: string; isSubmission?: boolean } | null>(null)

  useEffect(() => {
    if (!localNotice) {
      return
    }

    const timeout = window.setTimeout(() => setLocalNotice(null), 3600)
    return () => window.clearTimeout(timeout)
  }, [localNotice])

  const keys = useMemo(() => draftKeys(audience, tenantId, userId), [audience, tenantId, userId])
  if (inBrowser && loadedKeys !== keys) {
    setLoadedKeys(keys)
    try {
      const saved = readDrafts(window.localStorage, keys)
      if (saved.length) setDrafts(saved)
    } catch {
      // Storage can be blocked or contain a damaged draft. Keep the cart usable in memory.
    }
  }

  useEffect(() => {
    try {
      dropLegacyDrafts(window.localStorage, keys)
    } catch {
      // Browsers can deny persistent storage.
    }
  }, [keys])

  useEffect(() => {
    if (!isHydrated || !keys.owned) return
    try {
      saveDrafts(window.localStorage, keys.owned, drafts)
    } catch {
      // Browsers can deny persistent storage.
    }
  }, [drafts, isHydrated, keys])

  const restrictions = [mode === "view_only" && "View only", syncEnabled === false && "Auto-sync is off"].filter(Boolean).join(" · ")
  const effectiveCanManageActions = canManageActions && !moduleDisabled && mode !== "view_only"

  const seatBase = !preview && catalogCustomerId && !moduleDisabled
    ? `/api/v1/${audience === "admin" ? "admin/" : ""}customers/${encodeURIComponent(catalogCustomerId)}/licenses/subscriptions` : null
  const base = previewSender ? "/preview/subscriptions" : seatBase
  const draftIds = drafts.filter(d => d.source === "subscription").map(d => d.partnerCenterSubscriptionId)
  const pages = useSubscriptionPages(base, activeTab === "subscriptions",
    { search: subscriptionSearch, status: subscriptionFilter, renewal }, draftIds, lastSyncAt, previewSender)
  const page = pages.server.page
  const checked = base ? pages.lookup.data ?? noSubscriptions : subscriptions
  // The time comes from the server's answers, so a wrong clock in the browser changes nothing. The clock moves on
  // at every deadline and at the end of the 48 hours of the sync, and when the tab is visible again. The list asks again then too.
  const answered = page?.returnWindow
  const windowAnswer = useMemo(() => renewal === "window" ? base ? answered : { syncNeeded: false, syncedAt: lastSyncAt } : undefined, [renewal, base, answered, lastSyncAt])
  const previewNow = previewTime === undefined ? undefined : new Date(previewTime).toISOString()
  const readAt = pages.serverTime ?? page?.returnWindow?.readAt ?? previewNow
  const now = useServerNow(readAt,
    [...(base ? page?.items ?? noSubscriptions : subscriptions), ...checked].flatMap(item => [Date.parse(item.cancellationAllowedUntilDate ?? ""), Date.parse(item.lastSeenAt ?? "") + 48 * 3_600_000 + 1])
      .concat(Date.parse(windowAnswer?.syncedAt ?? "") + 48 * 3_600_000 + 1), 60_000)
  const checking = !!base && draftIds.length > 0 && !pages.lookup.data
  const current = base ? activeTab === "subscriptions" ? pages.current : pages.ownership.data?.total
    : subscriptions.filter(item => !isDeletedStatus(item.status)).length
  const unavailable = error || (activeTab === "subscriptions" ? pages.server.failure && !page : pages.ownership.data === null)
  const hasFilters = subscriptionSearch || renewal || subscriptionFilter !== DEFAULT_SUBSCRIPTION_FILTER
  const matchingSubscriptions = useMemo(() => {
    const needle = normalize(subscriptionSearch)
    return [...subscriptions]
      .filter((item) => {
        if (renewal === "window" ? !matchesReturnWindow(item, now, windowAnswer?.syncedAt) : renewal && !matchesRenewal(item, renewal, now)) return false
        if (!needle) return true
        return normalize(`${item.friendlyName || ""} ${item.skuPartNumber || ""} ${item.offerId || ""}`).includes(needle)
      })
      .sort((left, right) => {
        const leftBucket = isHistoricalStatus(left.status) ? 2 : isSuspendedStatus(left.status) ? 1 : 0
        const rightBucket = isHistoricalStatus(right.status) ? 2 : isSuspendedStatus(right.status) ? 1 : 0
        // Return windows are listed by deadline, the same order as the server gives.
        const byDeadline = renewal === "window" ? Date.parse(left.cancellationAllowedUntilDate ?? "") - Date.parse(right.cancellationAllowedUntilDate ?? "") : 0
        return leftBucket - rightBucket || byDeadline || (right.quantity || 0) - (left.quantity || 0) || (left.friendlyName || "").localeCompare(right.friendlyName || "")
      })
  }, [subscriptionSearch, subscriptions, renewal, now, windowAnswer])
  const filteredSubscriptions = useMemo(() => matchingSubscriptions.filter(item => matchesSubscriptionStatus(item.status, subscriptionFilter)), [matchingSubscriptions, subscriptionFilter])

  const listed = base ? page?.items ?? noSubscriptions : filteredSubscriptions
  // Return windows hold only until their deadline and for 48 hours after the sync they were read from, also for an answer that stays
  // on screen because the next read failed. The counts follow the rows that have closed.
  const windowView = useMemo(() => windowAnswer && (!base || page) ? returnWindowView(listed, windowAnswer, now) : null,
    [windowAnswer, base, page, listed, now])
  const rows = windowView ? windowView.rows : listed
  const windowPages = useMemo(() => {
    if (!base || !windowView || !page) return pages
    // The total of the newest page already leaves out what had closed by then.
    const readAt = Date.parse(answered?.readAt ?? "")
    const closed = windowView.syncNeeded ? Infinity
      : listed.filter(item => !windowView.rows.includes(item) && !(Date.parse(item.cancellationAllowedUntilDate ?? "") <= readAt)).length
    const fewer = (count: number) => Math.max(0, count - closed)
    return { ...pages, server: { ...pages.server, page: { ...page, total: fewer(page.total),
      counts: { ...page.counts, all: fewer(page.counts.all), active: fewer(page.counts.active) } } } }
  }, [base, windowView, page, pages, listed, answered])

  function setTab(nextTab: TabKey) {
    const next = new URLSearchParams(searchParams.toString())
    next.set("tab", nextTab)
    next.delete("requestId")
    router.replace(`${pathname}?${next.toString()}`, { scroll: false })
  }

  function addDraft(nextDraft: LicenseBasketDraft) {
    setLocalNotice(null)
    setDrafts((current) => {
      const existingIndex = current.findIndex((item) => item.id === nextDraft.id)
      if (existingIndex >= 0) {
        const updated = [...current]
        updated[existingIndex] = nextDraft
        return updated
      }
      return [...current, nextDraft]
    })
  }

  function handleAddSubscription(item: LicenseSubscriptionSummaryItem) {
    addDraft(buildDraftFromSubscription(item))
  }

  function updateDraft(draftId: string, patch: Partial<LicenseBasketDraft>) {
    setDrafts((current) => current.map((draft) => {
      if (draft.id !== draftId) return draft
      const next = { ...draft, ...patch }
      return next.source === "subscription" ? { ...next, seen: seenAfterEdit(draft, next, itemFor(draft)) } : next
    }))
  }

  /** Takes the request as it is now: the timing it would have, the seats and the date. */
  function confirmDraft(draftId: string) {
    setDrafts((current) => current.map((draft) => {
      if (draft.id !== draftId) return draft
      const item = itemFor(draft)
      const next = { ...draft, timing: draftSeen(draft, item).timing }
      return { ...next, seen: draftSeen(next, item) }
    }))
  }

  // The button that was used disappears. Keep keyboard users in the cart.
  function stayInCart() {
    const cart = document.getElementById("request-cart")
    if (cart?.contains(document.activeElement)) cart.focus({ preventScroll: true })
  }

  function removeDraft(draftId: string) {
    stayInCart()
    const draft = drafts.find((item) => item.id === draftId)
    if (!draft) return
    setDrafts((current) => current.filter((item) => item.id !== draftId))
    setLocalNotice({ tone: "info", message: `${draft.title} removed from requests.` })
    if (drafts.length === 1) setIsReviewOpen(false)
  }

  const itemFor = (draft: LicenseBasketDraft) => draft.source === "subscription"
    ? checked.find(row => row.partnerCenterSubscriptionId === draft.partnerCenterSubscriptionId) : undefined

  function offerChanged(draft: LicenseBasketDraft, item: LicenseSubscriptionSummaryItem) {
    return (!!draft.targetOfferId && item.offerId !== draft.targetOfferId) ||
      (!!draft.targetSkuId && item.skuPartNumber !== draft.targetSkuId)
  }

  // A saved change can outlive the subscription state that allowed it. Never silently change the request.
  const outdated = drafts.filter(draft => {
    if (draft.source !== "subscription" || isLoading || checking) return false
    const item = checked.find(row => row.partnerCenterSubscriptionId === draft.partnerCenterSubscriptionId)
    return !item || item.isAzurePlan || offerChanged(draft, item) || !subscriptionChanges(item.status, item.isUsageBased).includes(draft.actionType)
  })
  // A refresh can change what a draft means, for example 60 of 68 seats at renewal after the inventory fell to 50.
  const changes = new Map(drafts.flatMap(draft => {
    const found = isLoading || checking || outdated.includes(draft) ? [] : draftChanges(draft, itemFor(draft))
    return found.length ? [[draft.id, found] as const] : []
  }))
  const reductions = new Map<string, { item: LicenseSubscriptionSummaryItem; count: number }>()
  for (const draft of drafts) {
    if (draft.source !== "subscription" || outdated.includes(draft) || isLoading) continue
    const item = checked.find(row => row.partnerCenterSubscriptionId === draft.partnerCenterSubscriptionId)
    const count = reductionSize(draft.actionType, draft.requestedQuantity, item?.quantity)
    if (item && count && !renewalChoice(draft.actionType, draft.requestedQuantity, item, draft.timing).atRenewal) reductions.set(draft.id, { item, count })
  }
  const reportFor = useReducibleSeats(seatBase, Array.from(reductions.values(), entry => entry.item),
    JSON.stringify(Array.from(reductions.values(), entry => entry.count)))

  // Seat readings bring their own difference to the browser's clock.
  const seatNow = useServerNow(previewNow, Array.from(reductions.values()).flatMap(({ item }) => {
    const report = reportFor(item)
    return report ? report.windows.map(window => Date.parse(window.until) + (report.clockOffset ?? 0)) : []
  }), 60_000)

  function timing(draft: LicenseBasketDraft) {
    if (draft.source !== "subscription") return null
    const item = checked.find(row => row.partnerCenterSubscriptionId === draft.partnerCenterSubscriptionId)
    // At renewal there is no cancellation period to explain.
    const choice = renewalChoice(draft.actionType, draft.requestedQuantity, item, draft.timing)
    if (choice.atRenewal) return null
    const deadline = item ? changeNotice(item, draft.actionType, draft.requestedQuantity, now) : null
    const reduction = reductions.get(draft.id)
    if (!reduction) return deadline
    const { item: { autoRenewEnabled }, count } = reduction
    const report = preview ? previewSeats?.(reduction.item) ?? null : reportFor(reduction.item)
    const seats = seatNotice(report, count, choice.date, seatNow, autoRenewEnabled ?? null)
    // Without a number from Microsoft the cancellation deadline is still the best hint.
    return report?.reported || !deadline ? seats : `${deadline} ${seats}`
  }

  const invalidQuantity = drafts.some(draft => isDraftQuantityEditable(draft) && !validQuantity(Number(draft.requestedQuantity)))
  const cannotSubmit = !effectiveCanManageActions || !drafts.length || checking || isLoading || isSubmitting || outdated.length > 0 || changes.size > 0 || invalidQuantity

  // Checked in the review dialog only, so a typing mistake never locks the button that opens it.
  const invalidSeats = drafts.some(draft => readSeatFields(withoutOtherReadings(draft, audience === "admin", itemFor(draft)), now).error)

  async function submitDrafts() {
    if (!onSubmitBasket || cannotSubmit || invalidSeats) return
    // The choice becomes part of the request: the renewal date is the one the person was shown.
    const result = await onSubmitBasket(drafts.map(entered => {
      const draft = withoutOtherReadings(entered, audience === "admin", itemFor(entered))
      const choice = renewalChoice(draft.actionType, draft.requestedQuantity, itemFor(draft), draft.timing)
      return choice.atRenewal ? { ...draft, atRenewal: true, renewalDate: choice.date! } : { ...draft, atRenewal: false, renewalDate: undefined }
    }))
    if (result.submittedDraftIds.length === 0) return
    setDrafts((current) => current.filter((item) => !result.submittedDraftIds.includes(item.id)))
    // Requests that were refused stay open beside their reason.
    if (result.submittedDraftIds.length < drafts.length) return
    setLocalNotice({ tone: "success", message: `${result.submittedDraftIds.length} request${result.submittedDraftIds.length === 1 ? "" : "s"} submitted.`, isSubmission: true })
    setIsReviewOpen(false)
    window.dispatchEvent(new Event("requests-changed"))
  }

  // Keep the cart and the review dialog on the same estimates. Drafts never contain amounts.
  const showPrices = Boolean(priceCustomerId || previewPrices)
  const trials = new Set(offers?.filter(offer => offer.trial).map(offerId))
  const purchases = drafts.filter(d => d.actionType === "buy" && !trials.has(d.targetSkuId))
  const products = catalog ? purchases.flatMap(draft => {
    const product = draftPriceKey(draft)
    return product ? [{ id: draft.id, product, quantity: Number(draft.requestedQuantity) }] : []
  }) : []
  const cartPrices = useOfferPrices(priceCustomerId, products, previewPrices)
  const additions = drafts.flatMap(draft => {
    const item = itemFor(draft)
    const selection = seatSelection(draft.actionType, Number(draft.requestedQuantity), item)
    return item && selection && !outdated.includes(draft) ? [{ item, selection }] : []
  })
  const liveSeats = useSeatPrices(priceCustomerId, additions.map(line => line.selection), lastSyncAt)
  const seatPrices: SeatPrices | null | undefined = previewPrices ? previewSeatPrices() : liveSeats
  function previewSeatPrices() {
    const selections = additions.map(({ item, selection }) => {
      const offer = offers?.find(o => o.productId === item.offerId)
      const plan = offer?.terms.find(t => t.termDuration === item.termDuration && normalize(t.billingPlan) === normalize(item.billingCycle))
      return { product: offer && plan ? `${offerId(offer)}:${plan.termDuration}:${plan.billingPlan}` : "", quantity: selection.quantity }
    })
    const preview = previewPrices!(selections)
    return { currency: preview.currency, items: additions.map(({ item, selection }, i) => ({
      ...selection, billingCycle: item.billingCycle?.toUpperCase() ?? null, unitPrice: preview.items[i]?.unitPrice ?? null,
    })) }
  }

  const lookupFailed = checking && pages.lookup.data === null
  function linePrice(draft: LicenseBasketDraft) {
    if (!showPrices) return { unit: null, total: null }
    if (draft.actionType === "buy") return cartLinePrice({
      kind: "purchase", trial: catalog && trials.has(draft.targetSkuId),
      offer: products.find(item => item.id === draft.id), prices: cartPrices,
    })
    return cartLinePrice({
      kind: "subscription", action: draft.actionType, quantity: Number(draft.requestedQuantity),
      item: lookupFailed ? null : itemFor(draft), prices: seatPrices,
    })
  }
  const prices = new Map(drafts.map(draft => [draft.id, linePrice(draft)]))
  const summary = !showPrices || invalidQuantity || outdated.length || lookupFailed ? null : cartSummary([...prices.values()])

  function renderShopTab() {
    if (moduleDisabled) return null
    if (base && pages.ownership.data === undefined) return <LicenseWorkbenchSkeleton activeTab="shop" />
    if (catalog === undefined) return <LicenseWorkbenchSkeleton activeTab="shop" />
    if (catalog === null) return <div className="empty-panel" role="alert">
      <p className="empty-panel-title">Could not load the license catalogue</p>
      <p className="empty-panel-copy">Try again in a few minutes.</p>
      <Button variant="outline" onClick={onRetryPreview ?? live.retry}>Retry</Button>
    </div>
    if (!catalog.listMonth) return <div className="empty-panel" role="status">
      <p className="empty-panel-title">No price list available</p>
      <p className="empty-panel-copy">{audience === "admin"
        ? <><a className="summary-link" href={catalogCustomerId ? `${ADMIN_PREFIX}/settings/price-lists?customerId=${encodeURIComponent(catalogCustomerId)}` : "/preview/price-lists"}>Upload the price list for {countryName(catalog.market)}</a> to fill the shop.</>
        : <>Ask your partner to upload the price list for {countryName(catalog.market)}.</>}</p>
    </div>
    return <>{shopNotice}{base && pages.ownership.data === null
      ? <p role="alert">Could not check which licenses you already have. <Button variant="outline" onClick={pages.ownership.retry}>Retry</Button></p> : null}<LicenseShop catalog={catalog} subscriptions={pages.ownership.data?.items ?? subscriptions} priceCustomerId={priceCustomerId} previewPrices={previewPrices}
      canRequest={effectiveCanManageActions} disabled={Boolean(isSubmitting)} onAdd={addDraft} favourites={favourites} /></>
  }

  function requestLabel(item: LicenseSubscriptionSummaryItem) {
    if (item.isAzurePlan) return azureHref ? "Open Azure" : null
    if (!subscriptionChanges(item.status).length) return null
    return isSuspendedStatus(item.status) ? "Request reactivation" : "Request change"
  }

  function subscriptionAction(item: LicenseSubscriptionSummaryItem, subject: string, close?: () => void) {
    const label = requestLabel(item)
    if (!label) return null
    if (item.isAzurePlan) return <a className="summary-link" href={azureHref}>{label}</a>
    return <Button type="button" variant="outline" size="sm" aria-label={`${label} for ${subject}`} onClick={() => { close?.(); handleAddSubscription(item) }}
      disabled={!effectiveCanManageActions || Boolean(isSubmitting)}>{label}</Button>
  }

  // Keep the planner out of the saved cart. Reviewing one renewal must never submit other drafts.
  function openPlan(item: LicenseSubscriptionSummaryItem) {
    if (!item.renewalRequest?.date || planningIssue(item, effectiveCanManageActions, now)) return
    const draft = buildDraftFromSubscription(item)
    setPlan({ ...draft, actionType: item.renewalRequest.possible && (item.quantity ?? 0) > 1 ? "change_quantity" : "cancel",
      timing: "renewal", atRenewal: true, renewalDate: item.renewalRequest.date })
  }

  function reviewPlan(draft: LicenseBasketDraft) {
    const item = rows.find(row => row.partnerCenterSubscriptionId === draft.partnerCenterSubscriptionId)
    const issue = !item || item.renewalRequest?.date !== draft.renewalDate || item.quantity !== draft.seen?.seats ||
      offerChanged(draft, item) ||
      `subscription-${item.id}` !== draft.id || draft.actionType === "change_quantity" && !item.renewalRequest?.possible ? "The subscription changed. Close this request and check the list again."
      : planningIssue(item, effectiveCanManageActions, now)
    const choice = renewalChoice(draft.actionType, draft.requestedQuantity, item, "renewal")
    const reading = withoutOtherReadings(draft, audience === "admin", item)
    const disabled = !!issue || !choice.atRenewal || isSubmitting || !onSubmitBasket || !!readSeatFields(reading, now).error
    const close = () => setPlan(undefined)
    async function submit() {
      if (disabled || !onSubmitBasket) return
      const result = await onSubmitBasket([reading])
      if (base) void pages.server.refresh()
      if (!result.submittedDraftIds.includes(draft.id)) return
      close()
      // The open request replaces the button that opened the dialog.
      requestAnimationFrame(() => document.getElementById(`planner-${item?.id}`)?.closest("button")?.focus({ preventScroll: true }))
      setLocalNotice({ tone: "success", message: "Renewal request submitted.", isSubmission: true })
      window.dispatchEvent(new Event("requests-changed"))
    }
    return <RequestReviewDialog isSubmitting={!!isSubmitting} onClose={close}>
      <div className="modal-header"><div>
        <h2 id="license-review-title" className="modal-title">Record renewal request</h2>
        <p className="modal-description">At renewal on {renewalDay(draft.renewalDate)}. {renewalPromise(true)}</p>
      </div></div>
      <div className="modal-content">
        {issue ? <p role="alert">{issue}</p> : <div className="license-draft-list">
          <BasketEditor renewalOnly now={now} draft={draft} audience={audience} item={item} isSubmitting={!!isSubmitting}
            price={{ unit: null, total: null }} timing={draft.actionType === "change_quantity" ? "Enter a lower total of at least one seat." : "Cancel the subscription at term end."}
            onUpdate={(_, patch) => setPlan({ ...draft, ...patch })} />
        </div>}
        {notice?.tone === "error" && <p role="alert">{notice.message}</p>}
      </div>
      <div className="modal-footer">
        <Button variant="ghost" onClick={close} disabled={!!isSubmitting}>Cancel</Button>
        <Button onClick={() => void submit()} disabled={disabled}>{mode === "approval_required" ? "Submit for approval" : "Submit request"}</Button>
      </div>
    </RequestReviewDialog>
  }

  function outdatedDraft(draft: LicenseBasketDraft) {
    const item = itemFor(draft)
    return <article key={draft.id} className="license-cart-line">
      <strong>{draft.title}</strong>
      <p role="alert">{item && offerChanged(draft, item)
        ? "The offer or SKU changed. Remove the draft and add the subscription again."
        : "This change is unavailable. Remove the draft and check the subscription again."}</p>
      <Button variant="ghost" size="sm" disabled={isSubmitting} onClick={() => removeDraft(draft.id)}>Remove request</Button>
    </article>
  }

  function renderSubscriptionsTab() {
    if (!base && error && !subscriptions.length) return <p className="empty-panel" role="status">Subscriptions are unavailable. Reload the page to try again.</p>
    const hasSubscriptions = base ? page?.counts.all : subscriptions.length
    const empty = <EmptyCard title={hasFilters ? "No subscriptions match your filters" : hasSubscriptions ? "No active subscriptions" : "No subscriptions yet"}>{hasFilters ? "Clear the filters to see active subscriptions." : hasSubscriptions ? "Select All to see other subscription statuses." : audience === "admin" ? "Sync now to discover subscriptions, or browse the catalogue to prepare a request." : "Browse the catalogue to prepare a request, or ask your partner to sync subscriptions."}</EmptyCard>
    // Old data cannot say whether a window is open. The list is empty then, and says why.
    const windowSync = windowView?.syncNeeded
    const stale = windowSync ? <EmptyCard title="Sync needed to check the window">{windowView?.syncedAt ? `Licenses were last synced on ${formatDateTime(windowView.syncedAt)}.` : "Licenses have never been synced."}</EmptyCard> : null
    return <>
      {renewal === "window" && !windowSync && <p className="license-console-operational-note">Return windows are open until the time shown under Current term, in Vienna time. Prepare a change for a subscription to see how many seats can be returned.</p>}
      <SubscriptionInventory staff={audience === "admin"} reminderCustomer={seatBase ? catalogCustomerId : null} preview={preview} seatBase={seatBase} cartReading={reportFor} previewSeats={previewSeats} orders={links.orders} onPlan={openPlan} userId={userId} matching={matchingSubscriptions} rows={rows} pages={base ? windowPages : undefined}
        status={subscriptionFilter} renewal={renewal} now={now} readAt={readAt} search={subscriptionSearch} onSearch={setSubscriptionSearch}
        canRequest={effectiveCanManageActions} empty={stale ?? empty} action={subscriptionAction} requestLabel={requestLabel} />
    </>
  }

  const tabs: Array<[TabKey, string]> = [["shop", "Catalogue"], ["subscriptions", "Subscriptions"]]
  const customerExport = exportCustomerId && (activeTab === "subscriptions"
    ? exportPath(exportCustomerId, subscriptionFilter, subscriptionSearch, renewal) : exportPath(exportCustomerId))
  const previewExport = preview ? "data:text/csv;charset=utf-8,Customer%2CSubscription%0AContoso%2CExample" : undefined

  return (
    <div className="portal-page-stack license-page-stack license-console-page">
      <header className="autopilot-page-header">
        <div>
          <h1 className="page-heading">Licenses</h1>
          <div className="autopilot-stats" aria-live="polite">
            {unavailable ? <span>Subscriptions unavailable</span> : isLoading || current == null ? <span>Loading licenses...</span> : <span><b>{current}</b> subscriptions</span>}
            <span>Last sync {formatDateTime(lastSyncAt, "not recorded")}{lastSyncAt && now - Date.parse(lastSyncAt) > 48 * 60 * 60 * 1000 ? " · Data may be out of date" : null}<InventoryUpdate area="licenses" customerId={catalogCustomerId} admin={audience === "admin"} at={lastSyncAt} preview={preview} /></span>
          </div>
        </div>
        <div className="autopilot-page-actions">
          {customerExport && !(comparing && activeTab === "subscriptions") && <details className="license-exports"
            onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) event.currentTarget.open = false }}
            onKeyDown={event => {
              if (event.key !== "Escape" || !event.currentTarget.open) return
              event.stopPropagation()
              event.currentTarget.open = false
              event.currentTarget.querySelector("summary")?.focus()
            }}>
            <summary className="ui-button ui-button-outline ui-button-size-default">Export CSV <ChevronDown aria-hidden="true" /></summary>
            <div>
              <a download href={previewExport ? `${previewExport}#${customerExport}` : customerExport}>This customer{activeTab === "subscriptions" && ", current filters"}</a>
              <a download href={previewExport ?? "/api/v1/admin/licenses/export"}>All customers</a>
            </div>
          </details>}
          {headerActions}
          {effectiveCanManageActions && (activeTab === "shop" || drafts.length > 0) ? <a className="ui-button ui-button-outline cart-jump" href="#request-cart"><ShoppingCart aria-hidden="true" />View cart ({drafts.length})</a> : null}
        </div>
      </header>
      {restrictions && !moduleDisabled && <p className="license-console-operational-note">{restrictions}
        {audience === "admin" && <> · <a className="summary-link" href={links.customer}>Customer settings</a></>}
      </p>}
      {localNotice ? <div className={`license-console-toast notice-banner-${localNotice.tone}`} role="status" aria-live="polite">
        <span>{localNotice.message}</span>
        {localNotice.isSubmission && <a className="license-console-inline-link" href={links.orders}>View requests</a>}
        <button type="button" onClick={() => setLocalNotice(null)} aria-label="Dismiss notification">×</button>
      </div> : null}
      {notice ? <div className={`notice-banner notice-banner-${notice.tone}`} role="status">{notice.message}</div> : null}
      {error ? <div className="notice-banner notice-banner-error" role="alert">{error} Try loading the page again.</div> : null}
      {moduleDisabled ? <div className="notice-banner notice-banner-info" role="status">{moduleDisabledMessage || "Licenses are not enabled. Ask your organisation’s administrator about portal access."}</div> : !effectiveCanManageActions && mode !== "view_only" ? <p className="license-console-operational-note">New requests are unavailable with your current access. Ask your partner administrator.</p> : null}
      <Tabs id="license" label="License views" active={activeTab} onChange={setTab} tabs={tabs.map(([key, label]) => ({ key, label }))} />
      <div className="license-workspace-with-cart">
        <section id={`license-panel-${activeTab}`} role="tabpanel" aria-labelledby={`license-tab-${activeTab}`} className="autopilot-table-region">
          {!isLoading && !error && !comparing && activeTab === "subscriptions" ? <span className="sr-only" role="status">{page?.total ?? filteredSubscriptions.length} subscriptions</span> : null}
          {isLoading ? <LicenseWorkbenchSkeleton activeTab={activeTab} /> : <>
            {activeTab === "shop" ? renderShopTab() : null}
            {activeTab === "subscriptions" && <>
              {(seatBase || previewComparison) && <div>
                <Button variant="outline" aria-pressed={comparing} onClick={() => setComparing(!comparing)}>
                  {comparing ? "Back to subscriptions" : "Compare months"}
                </Button>
              </div>}
              {comparing && (seatBase || previewComparison)
                ? <SeatComparison admin={audience === "admin"} key={JSON.stringify([seatBase, lastSyncAt])} base={seatBase} preview={previewComparison} />
                : renderSubscriptionsTab()}
            </>}
          </>}
        </section>
        {effectiveCanManageActions && ((!comparing && !planner) || activeTab !== "subscriptions" || drafts.length > 0) && <aside id="request-cart" tabIndex={-1} className="license-request-cart" aria-labelledby="license-cart-title">
          <div className="license-cart-heading"><h2 id="license-cart-title">Request cart <span>({drafts.length})</span></h2></div>
          {checking && (pages.lookup.data === null
            ? <p role="alert">Could not check saved requests. <Button onClick={pages.lookup.retry}>Retry</Button></p>
            : <p role="status">Checking saved requests...</p>)}
          {drafts.length === 0 ? <p className="license-cart-empty">Add a product or subscription change.</p> : <div className="license-cart-lines">
            {drafts.map((draft) => outdated.includes(draft) ? outdatedDraft(draft) : <CartLine key={draft.id} draft={draft} audience={audience} item={itemFor(draft)} changes={changes.get(draft.id)} onConfirm={confirmDraft} timing={timing(draft)} price={prices.get(draft.id)!} isSubmitting={Boolean(isSubmitting) || !effectiveCanManageActions} onUpdate={updateDraft} onRemove={removeDraft} />)}
          </div>}
          <div className="license-cart-footer">
            {effectiveCanManageActions && <p className="license-console-operational-note">STYRIMP only records requests. A partner administrator orders in Partner Center.</p>}
            {invalidQuantity && <p role="alert">Enter a positive whole number of seats.</p>}
            <CartTotal summary={summary} />
            {drafts.length > 0 ? <Button variant="ghost" size="sm" onClick={() => { stayInCart(); setDrafts([]) }} disabled={isSubmitting}>Clear drafts</Button> : null}
            <Button onClick={() => setIsReviewOpen(true)} disabled={cannotSubmit}>Review and submit</Button>
          </div>
        </aside>}
      </div>
      {planner && plan && reviewPlan(plan)}
      {effectiveCanManageActions && isReviewOpen ? <RequestReviewDialog isSubmitting={Boolean(isSubmitting)} onClose={() => setIsReviewOpen(false)}>
        <div className="modal-header"><div><h2 id="license-review-title" className="modal-title">Review requests</h2><p className="modal-description">Check {drafts.length} item{drafts.length === 1 ? "" : "s"} and add any context for the reviewer.</p></div></div>
        <div className="modal-content">
          <div className="license-draft-list">
            {drafts.map((draft) => outdated.includes(draft) ? outdatedDraft(draft) : <BasketEditor key={draft.id} now={now} draft={draft} audience={audience} item={itemFor(draft)} changes={changes.get(draft.id)} onConfirm={confirmDraft} timing={timing(draft)} price={prices.get(draft.id)!} isSubmitting={Boolean(isSubmitting) || !effectiveCanManageActions} onUpdate={updateDraft} onRemove={removeDraft} />)}
          </div>
          {notice ? <p className={`notice-banner notice-banner-${notice.tone}`} role={notice.tone === "error" ? "alert" : "status"}>{notice.message}</p> : null}
        </div>
        <div className="modal-footer">
          {invalidQuantity && <p role="alert">Enter a positive whole number of seats.</p>}
          <CartTotal summary={summary} />
          <Button variant="ghost" onClick={() => setIsReviewOpen(false)} disabled={Boolean(isSubmitting)}>Cancel</Button>
          <Button onClick={() => void submitDrafts()} disabled={cannotSubmit || invalidSeats}>{isSubmitting ? "Submitting requests..." : mode === "approval_required" ? "Submit for approval" : "Submit requests"}</Button>
        </div>
      </RequestReviewDialog> : null}
    </div>
  )
}
