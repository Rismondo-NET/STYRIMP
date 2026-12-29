"use client"

import InventoryUpdate from "@/components/InventoryUpdate"
import { reductionSize, seatNotice, type SeatReport } from "@/lib/reducible-seats"
import { useReducibleSeats } from "./useReducibleSeats"
import { useLicenseCatalog } from "./liveCatalog"
import { CatalogQuantityControl, countryName, LicenseShop } from "./LicenseShop"
import { SubscriptionInventory } from "./SubscriptionInventory"
import { ProductMark } from "./ProductMark"
import { cancellationLabel, changeNotice, matchesRenewal, renewalFilters, renewalLabel, renewalSort, type RenewalFilter } from "@/lib/subscription-dates"
import { formatDateTime } from "@/lib/datetime"
import { draftKeys, readDrafts, saveDrafts } from "./draft-storage"
import { offerTotals, validQuantity } from "@/lib/billing"
import { useOfferPrices, type PreviewPrices } from "./useOfferPrices"
import { keepInAddress } from "@/lib/address"
import { useBusy } from "@/lib/busy"
import { buildLinks } from "@/lib/navigation"
import { useEffect, useMemo, useRef, useState, type ReactNode } from "react"
import { usePathname, useRouter, useSearchParams } from "next/navigation"
import { SearchField, Match } from "@/components/ui/search"
import { useTableSort } from "@/components/ui/table-sort"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { Skeleton } from "@/components/ui/skeleton"
import { ChevronDown, ListChecks, ShoppingCart } from "lucide-react"
import { cn } from "@/lib/utils"
import type { LicenseSubscriptionSummaryItem } from "@/types/customers"
import { draftPriceKey, isAzurePlanSubscription, offerId, type LicenseCatalog } from "./catalog"
import { DEFAULT_SUBSCRIPTION_FILTER, isDeletedStatus, isHistoricalStatus, matchesSubscriptionStatus, exportPath, subscriptionChanges, subscriptionStatusLabel } from "./subscription-status"

type CommerceMode = "view_only" | "approval_required" | "self_service"
type NoticeTone = "success" | "info" | "error"
type TabKey = "shop" | "subscriptions"
export type BasketLineKind = "existing_subscription_change" | "new_product_request" | "new_subscription_request" | "new_azure_request"

export type LicenseBasketDraft = {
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
}

export type SubmitBasketResult = {
  submittedDraftIds: string[]
}

type LicenseWorkbenchProps = {
  audience: "admin" | "customer"
  tenantId: string
  commerceMode: string
  subscriptions: LicenseSubscriptionSummaryItem[]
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

function subscriptionStatusClass(status?: string | null) {
  if (isSuspendedStatus(status)) return "license-pill warning"
  if (normalize(status) !== "active") return "license-pill muted"
  return "license-pill success"
}

function isDraftQuantityEditable(draft: LicenseBasketDraft) {
  if (draft.lineKind === "existing_subscription_change") {
    return normalize(draft.actionType) === "change_quantity"
  }

  return draft.lineKind !== "new_azure_request"
}

function buildDraftFromSubscription(item: LicenseSubscriptionSummaryItem): LicenseBasketDraft {
  return {
    id: `subscription-${item.id}`,
    source: "subscription",
    lineKind: "existing_subscription_change",
    title: item.friendlyName || item.skuPartNumber || item.partnerCenterSubscriptionId,
    subtitle: `${formatNumber(item.quantity)} seats • ${item.billingCycle || item.termDuration || "Current subscription"}`,
    actionType: isSuspendedStatus(item.status) ? "reactivate" : "change_quantity",
    partnerCenterSubscriptionId: item.partnerCenterSubscriptionId,
    requestedQuantity: item.quantity?.toString() || "",
    requestedSeatDelta: "",
    targetOfferId: item.offerId || "",
    targetSkuId: item.skuPartNumber || "",
    targetAzureSubscriptionName: "",
    confirmationNote: "",
    sourceStatus: item.status || "active",
  }
}

function DraftMark({ draft }: { draft: LicenseBasketDraft }) {
  return <ProductMark title={[draft.title, draft.productTitle, draft.targetSkuId].join(" ")} category={draft.category} />
}

function EmptyCard({ title, children }: { title: string; children: ReactNode }) {
  return (
    <div role="status" className="license-console-empty-card license-console-empty-card-with-icon">
      <span className="license-empty-state-icon" aria-hidden="true"><ListChecks /></span>
      <strong>{title}</strong>
      <span>{children}</span>
    </div>
  )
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

type CartSummary = { totals: string[]; notes: string[]; loading: boolean }

function CartTotal({ summary }: { summary: CartSummary | null }) {
  if (!summary) return null
  return <div className="license-cart-total" aria-live="polite">
    <span>Estimated total, excl. VAT</span>
    <div>{summary.loading ? <span>Updating prices...</span> : summary.totals.length
      ? summary.totals.map(total => <strong key={total}>{total}</strong>) : <strong>Price on request</strong>}</div>
    {!summary.loading && summary.notes.map(note => <p key={note}>{note}</p>)}
  </div>
}

const changeLabels: Record<string, string> = {
  change_quantity: "Seat change", suspend: "Suspension", reactivate: "Reactivation", cancel: "Cancellation",
}

function ChangeOptions({ draft }: { draft: LicenseBasketDraft }) {
  return subscriptionChanges(draft.sourceStatus).map(action => <option value={action} key={action}>{changeLabels[action]}</option>)
}

function BasketEditor({ draft, price, timing, isSubmitting, onUpdate, onRemove }: {
  draft: LicenseBasketDraft
  price: DraftPrice
  timing: string | null
  isSubmitting: boolean
  onUpdate: (draftId: string, patch: Partial<LicenseBasketDraft>) => void
  onRemove: (draftId: string) => void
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
            <p>{draft.subtitle}</p>
            {price.unit && <p>{price.unit}</p>}
          </div>
        </div>
        <Button type="button" variant="ghost" size="sm" onClick={() => onRemove(draft.id)} disabled={isSubmitting}>Remove request</Button>
      </div>

      {timing && <p className="license-console-muted-copy">{timing}</p>}
      <div className={cn("license-console-form-grid", !(quantityEditable && draft.lineKind === "existing_subscription_change") && "license-draft-simple-fields")}>
        {quantityEditable ? <label>
          <span className="field-label">Seats</span>
          <CatalogQuantityControl quantity={quantity} disabled={isSubmitting}
            onDecrease={() => onUpdate(draft.id, { requestedQuantity: String(Math.max(1, safeQuantity - 1)) })}
            onIncrease={() => onUpdate(draft.id, { requestedQuantity: String(safeQuantity + 1) })}
            onChange={(value) => onUpdate(draft.id, { requestedQuantity: value.replace(/[^0-9]/g, "") })} />
          {price.total && <span className="license-draft-amount">{price.total}</span>}
        </label> : null}
        {draft.lineKind === "existing_subscription_change" ? (
          <label>
            <span className="field-label">Change type</span>
            <select className="ui-input" value={draft.actionType} onChange={(event) => onUpdate(draft.id, { actionType: event.target.value })} disabled={isSubmitting}>
              <ChangeOptions draft={draft} />
            </select>
          </label>
        ) : null}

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

function RequestReviewDialog({ children, isSubmitting, onClose }: { children: ReactNode; isSubmitting: boolean; onClose: () => void }) {
  const dialogRef = useRef<HTMLDialogElement>(null)
  useEffect(() => {
    const returnFocus = document.activeElement as HTMLElement | null
    const dialog = dialogRef.current
    dialog?.showModal()
    return () => {
      dialog?.close()
      returnFocus?.focus()
      // The review button is disabled once the cart is empty.
      if (document.activeElement !== returnFocus) document.getElementById("request-cart")?.focus()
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

function CartLine({ draft, price, timing, isSubmitting, onUpdate, onRemove }: {
  draft: LicenseBasketDraft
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
    {isDraftQuantityEditable(draft) ? <div className="license-cart-quantity"><CatalogQuantityControl quantity={quantity} disabled={isSubmitting}
      onDecrease={() => onUpdate(draft.id, { requestedQuantity: String(Math.max(1, safeQuantity - 1)) })}
      onIncrease={() => onUpdate(draft.id, { requestedQuantity: String(safeQuantity + 1) })}
      onChange={(value) => onUpdate(draft.id, { requestedQuantity: value.replace(/[^0-9]/g, "") })} />{price.total && <span className="license-draft-amount">{price.total}</span>}</div> : null}
    {timing && <p className="license-console-muted-copy">{timing}</p>}
  </article>
}

export default function LicenseWorkbench({
  audience,
  tenantId,
  commerceMode,
  subscriptions,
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
  const offers = catalog?.items
  const activeTab: TabKey = normalize(searchParams.get("tab")) === "subscriptions" ? "subscriptions" : "shop"

  const subscriptionsSort = useTableSort()
  const status = searchParams.get("status")
  const subscriptionFilter = status === "suspended" || status === "deleted" || status === "all" ? status : DEFAULT_SUBSCRIPTION_FILTER
  const filter = searchParams.get("renewal")
  const renewal = filter && Object.hasOwn(renewalFilters, filter) ? filter as RenewalFilter : ""
  const [now, setNow] = useState(previewTime ?? Date.now)
  useEffect(() => {
    if (preview) return
    // Refresh at the next cancellation deadline, and at least once a minute for the calendar filter.
    const next = subscriptions.reduce((at, item) => {
      const deadline = Date.parse(item.cancellationAllowedUntilDate ?? "")
      return deadline > now ? Math.min(at, deadline) : at
    }, now + 60_000)
    const timer = window.setTimeout(() => setNow(Date.now()), Math.max(1, next - Date.now()))
    return () => window.clearTimeout(timer)
  }, [subscriptions, now, preview])

  const [selectedView, setSelectedView] = useState(false)
  const [subscriptionSearch, setSubscriptionSearch] = useState("")
  const [drafts, setDrafts] = useState<LicenseBasketDraft[]>(initialDrafts || [])
  const [isHydrated, setIsHydrated] = useState(false)
  const [isReviewOpen, setIsReviewOpen] = useState(false)
  const [localNotice, setLocalNotice] = useState<{ tone: NoticeTone; message: string; isSubmission?: boolean } | null>(null)

  useEffect(() => {
    if (!localNotice) {
      return
    }

    const timeout = window.setTimeout(() => setLocalNotice(null), 3600)
    return () => window.clearTimeout(timeout)
  }, [localNotice])

  const keys = useMemo(() => draftKeys(audience, tenantId, userId), [audience, tenantId, userId])
  useEffect(() => {
    try {
      const saved = readDrafts(window.localStorage, keys)
      if (saved.length) setDrafts(saved)
    } catch {
      // Storage can be blocked or contain a damaged draft. Keep the cart usable in memory.
    }
    setIsHydrated(true)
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

  const hasFilters = subscriptionSearch || renewal || subscriptionFilter !== DEFAULT_SUBSCRIPTION_FILTER
  const matchingSubscriptions = useMemo(() => {
    const needle = normalize(subscriptionSearch)
    return [...subscriptions]
      .filter((item) => {
        if (renewal && !matchesRenewal(item, renewal, now)) return false
        if (!needle) return true
        return normalize(`${item.friendlyName || ""} ${item.skuPartNumber || ""} ${item.offerId || ""}`).includes(needle)
      })
      .sort((left, right) => {
        const leftBucket = isHistoricalStatus(left.status) ? 2 : isSuspendedStatus(left.status) ? 1 : 0
        const rightBucket = isHistoricalStatus(right.status) ? 2 : isSuspendedStatus(right.status) ? 1 : 0
        return leftBucket - rightBucket || (right.quantity || 0) - (left.quantity || 0) || (left.friendlyName || "").localeCompare(right.friendlyName || "")
      })
  }, [subscriptionSearch, subscriptions, renewal, now])
  const filteredSubscriptions = useMemo(() => matchingSubscriptions.filter(item => matchesSubscriptionStatus(item.status, subscriptionFilter)), [matchingSubscriptions, subscriptionFilter])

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
    setDrafts((current) => current.map((item) => (item.id === draftId ? { ...item, ...patch } : item)))
  }

  function removeDraft(draftId: string) {
    const draft = drafts.find((item) => item.id === draftId)
    if (!draft) return
    setDrafts((current) => current.filter((item) => item.id !== draftId))
    setLocalNotice({ tone: "info", message: `${draft.title} removed from requests.` })
    if (drafts.length === 1) setIsReviewOpen(false)
  }

  // A saved change can outlive the subscription state that allowed it. Never silently change the request.
  const outdated = drafts.filter(draft => {
    if (draft.source !== "subscription" || isLoading) return false
    const item = subscriptions.find(row => row.partnerCenterSubscriptionId === draft.partnerCenterSubscriptionId)
    return !item || item.isAzurePlan || !subscriptionChanges(item.status).includes(draft.actionType)
  })
  const reductions = new Map<string, { item: LicenseSubscriptionSummaryItem; count: number }>()
  for (const draft of drafts) {
    if (draft.source !== "subscription" || outdated.includes(draft) || isLoading) continue
    const item = subscriptions.find(row => row.partnerCenterSubscriptionId === draft.partnerCenterSubscriptionId)
    const count = reductionSize(draft.actionType, draft.requestedQuantity, item?.quantity)
    if (item && count) reductions.set(draft.id, { item, count })
  }
  const seatBase = !preview && catalogCustomerId && !moduleDisabled
    ? `/api/v1/${audience === "admin" ? "admin/" : ""}customers/${encodeURIComponent(catalogCustomerId)}/licenses/subscriptions` : null
  const reportFor = useReducibleSeats(seatBase, Array.from(reductions.values(), entry => entry.item))

  function timing(draft: LicenseBasketDraft) {
    if (draft.source !== "subscription") return null
    const item = subscriptions.find(row => row.partnerCenterSubscriptionId === draft.partnerCenterSubscriptionId)
    const deadline = item ? changeNotice(item, draft.actionType, draft.requestedQuantity, now) : null
    const reduction = reductions.get(draft.id)
    if (!reduction) return deadline
    const { item: { autoRenewEnabled, noEndDate, termEnd }, count } = reduction
    const report = preview ? previewSeats?.(reduction.item) ?? null : reportFor(reduction.item)
    const seats = seatNotice(report, count, noEndDate ? null : termEnd ?? null, now, autoRenewEnabled ?? null)
    // Without a number from Microsoft the cancellation deadline is still the best hint.
    return report?.reported || !deadline ? seats : `${deadline} ${seats}`
  }

  const invalidQuantity = drafts.some(draft => isDraftQuantityEditable(draft) && !validQuantity(Number(draft.requestedQuantity)))
  const cannotSubmit = !effectiveCanManageActions || !drafts.length || isLoading || isSubmitting || outdated.length > 0 || invalidQuantity

  async function submitDrafts() {
    if (!onSubmitBasket || cannotSubmit) return
    const result = await onSubmitBasket(drafts)
    if (result.submittedDraftIds.length === 0) return
    setDrafts((current) => current.filter((item) => !result.submittedDraftIds.includes(item.id)))
    // Requests that were refused stay open beside their reason.
    if (result.submittedDraftIds.length < drafts.length) return
    setLocalNotice({ tone: "success", message: `${result.submittedDraftIds.length} request${result.submittedDraftIds.length === 1 ? "" : "s"} submitted.`, isSubmission: true })
    setIsReviewOpen(false)
    window.dispatchEvent(new Event("requests-changed"))
  }

  // Trials have no price. Until the catalogue is known, a trial cannot be told from a license.
  const trials = new Set(offers?.filter((offer) => offer.trial).map(offerId))
  const pricedDrafts = catalog === undefined ? [] : drafts.flatMap((draft) => {
    const product = trials.has(draft.targetSkuId) ? null : draftPriceKey(draft)
    return product ? [{ id: draft.id, product, quantity: Number(draft.requestedQuantity) || 0 }] : []
  })
  const cartPrices = useOfferPrices(priceCustomerId, pricedDrafts, previewPrices)

  function draftPrice(draft: LicenseBasketDraft): DraftPrice {
    const line = pricedDrafts.find((item) => item.id === draft.id)
    if (!line) return { unit: (priceCustomerId || previewPrices) && trials.has(draft.targetSkuId) ? "Free trial" : null, total: null }
    return { unit: cartPrices.label(line.product, line.quantity), total: cartPrices.prices ? offerTotals(cartPrices.prices, [line]).totals[0] ?? null : null }
  }

  const cartSummary = ((): CartSummary | null => {
    if (invalidQuantity || !pricedDrafts.length || (!cartPrices.loading && !cartPrices.prices)) return null
    const { totals, unpriced } = cartPrices.prices ? offerTotals(cartPrices.prices, pricedDrafts) : { totals: [], unpriced: 0 }
    const notes = []
    if (unpriced && totals.length) notes.push(`Without ${unpriced} ${unpriced === 1 ? "item" : "items"} with price on request.`)
    if (drafts.some((draft) => draft.lineKind === "existing_subscription_change")) notes.push("Changes to existing subscriptions are not included.")
    return { totals, notes, loading: cartPrices.loading }
  })()

  function renderActiveToolbar() {
    if (activeTab !== "subscriptions" || audience === "admin") return null
    return <div className="license-console-toolbar-strip">
        <SearchField className="license-console-toolbar-search" label="Search subscriptions" placeholder="Name, SKU or offer ID" value={subscriptionSearch} onChange={setSubscriptionSearch} />
        <label className="license-console-toolbar-compact">
          <span className="sr-only">Subscription status</span>
          <select className="ui-input" value={subscriptionFilter} onChange={(event) => keepInAddress({ status: event.target.value === DEFAULT_SUBSCRIPTION_FILTER ? "" : event.target.value })}>
            <option value="active">Active</option><option value="suspended">Suspended</option><option value="deleted">Deleted or no longer listed</option><option value="all">All</option>
          </select>
        </label>
        <label className="license-renewal-filter">
          <span className="sr-only">Renewal or end</span>
          <select className="ui-input" value={renewal} onChange={event => keepInAddress({ renewal: event.target.value })}>
            <option value="">All renewal dates</option>
            {Object.entries(renewalFilters).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
          </select>
        </label>
        {hasFilters ? <Button variant="ghost" onClick={() => { setSubscriptionSearch(""); keepInAddress({ status: "", renewal: "" }) }}>Clear filters</Button> : null}
    </div>
  }

  function renderShopTab() {
    if (moduleDisabled) return null
    if (catalog === undefined) return <LicenseWorkbenchSkeleton activeTab="shop" />
    if (catalog === null) return <div className="empty-panel" role="alert">
      <p className="empty-panel-title">Could not load the license catalogue</p>
      <p className="empty-panel-copy">Try again in a few minutes.</p>
      <Button variant="outline" onClick={onRetryPreview ?? live.retry}>Retry</Button>
    </div>
    if (!catalog.listMonth) return <div className="empty-panel" role="status">
      <p className="empty-panel-title">No price list available</p>
      <p className="empty-panel-copy">{audience === "admin"
        ? <><a className="summary-link" href={catalogCustomerId ? `/admin/settings/price-lists?customerId=${encodeURIComponent(catalogCustomerId)}` : "/preview/price-lists"}>Upload the price list for {countryName(catalog.market)}</a> to fill the shop.</>
        : <>Ask your partner to upload the price list for {countryName(catalog.market)}.</>}</p>
    </div>
    return <>{shopNotice}<LicenseShop catalog={catalog} subscriptions={subscriptions} priceCustomerId={priceCustomerId} previewPrices={previewPrices}
      disabled={!effectiveCanManageActions || Boolean(isSubmitting)} onAdd={addDraft} /></>
  }

  function requestLabel(item: LicenseSubscriptionSummaryItem) {
    if (item.isAzurePlan) return azureHref ? "Open Azure" : null
    if (!subscriptionChanges(item.status).length) return null
    return isSuspendedStatus(item.status) ? "Request reactivation" : "Request change"
  }

  function subscriptionAction(item: LicenseSubscriptionSummaryItem, close?: () => void) {
    const label = requestLabel(item)
    if (!label) return null
    if (item.isAzurePlan) return <a className="summary-link" href={azureHref}>{label}</a>
    return <Button type="button" variant="outline" size="sm" onClick={() => { close?.(); handleAddSubscription(item) }}
      disabled={!effectiveCanManageActions || Boolean(isSubmitting)}>{label}</Button>
  }

  function renderSubscriptionsTab() {
    if (error && !subscriptions.length) return <p className="empty-panel" role="status">Subscriptions are unavailable. Reload the page to try again.</p>
    const empty = <EmptyCard title={hasFilters ? "No subscriptions match your filters" : subscriptions.length ? "No active subscriptions" : "No subscriptions yet"}>{hasFilters ? "Clear the filters to see active subscriptions." : subscriptions.length ? "Select All to see other subscription statuses." : audience === "admin" ? "Sync now to discover subscriptions, or browse the catalogue to prepare a request." : "Browse the catalogue to prepare a request, or ask your partner to sync subscriptions."}</EmptyCard>
    if (audience === "admin") return <SubscriptionInventory userId={userId} matching={matchingSubscriptions} rows={filteredSubscriptions}
      status={subscriptionFilter} renewal={renewal} now={now} search={subscriptionSearch} onSearch={setSubscriptionSearch}
      onSelectedView={setSelectedView} empty={empty} action={subscriptionAction} requestLabel={requestLabel} />
    return (
      <div className="table-wrap autopilot-table-wrap">
        <table className="ui-table license-console-data-table" aria-label="Customer subscriptions">
          <thead>
            <tr>{subscriptionsSort.header("product", "Subscription")}<th scope="col">Status</th>{subscriptionsSort.header("seats", "Seats / units")}<th scope="col">Billing / term</th>{subscriptionsSort.header("renewal", "Renewal")}<th scope="col">Request</th></tr>
          </thead>
          <tbody>
            {subscriptionsSort.order(filteredSubscriptions, {
              product: item => item.friendlyName || item.skuPartNumber || item.partnerCenterSubscriptionId,
              seats: item => item.quantity,
              renewal: renewalSort,
            }).map((item) => {
              const action = subscriptionAction(item)
              return (
                <tr key={item.id}>
                  <td>
                    <div className="license-console-table-product">
                      <ProductMark title={[item.friendlyName, item.skuPartNumber, item.offerId].join(" ")} />
                      <div>
                        <strong><Match text={item.friendlyName || item.skuPartNumber || item.partnerCenterSubscriptionId} query={subscriptionSearch} /></strong>
                        <span className="license-console-muted-copy detail-mono"><Match text={item.skuPartNumber || item.offerId || item.partnerCenterSubscriptionId} query={subscriptionSearch} /></span>
                        {subscriptionSearch && item.skuPartNumber && item.offerId && normalize(item.offerId).includes(normalize(subscriptionSearch)) ? <span className="license-console-muted-copy detail-mono"><Match text={item.offerId} query={subscriptionSearch} /></span> : null}
                        {isAzurePlanSubscription(item) ? <span className="license-console-muted-copy">One Azure Plan per customer</span> : null}
                      </div>
                    </div>
                  </td>
                  <td data-label="Status"><Badge variant="outline" className={subscriptionStatusClass(item.status)}>{subscriptionStatusLabel(item.status)}</Badge></td>
                  <td data-label="Seats / units">{formatNumber(item.quantity)}</td>
                  <td data-label="Billing / term"><div className="license-console-table-facts"><span>{item.billingCycle || "—"}</span><span>{item.termDuration || "—"}</span></div></td>
                  <td data-label="Renewal"><div className="license-renewal">
                    {renewalLabel(item)}
                    {normalize(item.status) === "active" && cancellationLabel(item, now) && <span className="license-console-muted-copy">{cancellationLabel(item, now)}</span>}
                    {normalize(item.status) === "not_returned" && <span className="license-console-muted-copy">Last seen {formatDateTime(item.lastSeenAt)}</span>}
                  </div></td>
                  <td>
                    {action && !item.isAzurePlan ? <div className="license-console-chip-row">{action}</div> : action ?? "—"}
                  </td>
                </tr>
              )
            })}
            {filteredSubscriptions.length === 0 ? <tr><td colSpan={6}>{empty}</td></tr> : null}
          </tbody>
        </table>
      </div>
    )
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
            {isLoading ? <span>Loading licenses...</span> : <span><b>{error ? "Unavailable" : subscriptions.filter((item) => !isDeletedStatus(item.status)).length}</b> subscriptions</span>}
            <span>Last sync {formatDateTime(lastSyncAt, "not recorded")}{lastSyncAt && now - Date.parse(lastSyncAt) > 48 * 60 * 60 * 1000 ? " · Data may be out of date" : null}<InventoryUpdate area="licenses" customerId={catalogCustomerId} admin={audience === "admin"} at={lastSyncAt} preview={preview} /></span>
          </div>
        </div>
        <div className="autopilot-page-actions">
          {customerExport && <details className="license-exports"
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
              {selectedView && <small>Selection does not change the export.</small>}
            </div>
          </details>}
          {headerActions}
          {drafts.length > 0 ? <a className="ui-button ui-button-outline cart-jump" href="#request-cart"><ShoppingCart aria-hidden="true" />View cart ({drafts.length})</a> : null}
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
      <div className="autopilot-workspace-tabs" role="tablist" aria-label="License views" onKeyDown={(event) => {
        if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return
        event.preventDefault()
        const index = tabs.findIndex(([tab]) => tab === activeTab)
        const nextIndex = event.key === "Home" ? 0 : event.key === "End" ? tabs.length - 1 : (index + (event.key === "ArrowRight" ? 1 : -1) + tabs.length) % tabs.length
        const nextTab = tabs[nextIndex][0]
        setTab(nextTab)
        document.getElementById(`license-tab-${nextTab}`)?.focus()
      }}>
        {tabs.map(([tab, label]) => <button key={tab} type="button" id={`license-tab-${tab}`} role="tab" aria-controls={`license-panel-${tab}`} aria-selected={activeTab === tab} tabIndex={activeTab === tab ? 0 : -1} className={activeTab === tab ? "is-active" : ""} onClick={() => setTab(tab)}>{label}</button>)}
      </div>
      <div className="license-workspace-with-cart">
        <section id={`license-panel-${activeTab}`} role="tabpanel" aria-labelledby={`license-tab-${activeTab}`} className="autopilot-table-region">
          {renderActiveToolbar()}
          {!isLoading && !error && activeTab === "subscriptions" ? <span className="sr-only" role="status">{filteredSubscriptions.length} subscriptions</span> : null}
          {isLoading ? <LicenseWorkbenchSkeleton activeTab={activeTab} /> : <>
            {activeTab === "shop" ? renderShopTab() : null}
            {activeTab === "subscriptions" ? renderSubscriptionsTab() : null}
          </>}
        </section>
        <aside id="request-cart" tabIndex={-1} className="license-request-cart" aria-labelledby="license-cart-title">
          <div className="license-cart-heading"><h2 id="license-cart-title">Request cart <span>({drafts.length})</span></h2></div>
          {drafts.length === 0 ? <p className="license-cart-empty">Add a product or subscription change.</p> : <div className="license-cart-lines">
            {drafts.map((draft) => outdated.includes(draft) ? <article key={draft.id} className="license-cart-line">
              <strong>{draft.title}</strong>
              <p role="alert">This change is unavailable. Remove the draft and check the subscription again.</p>
              <Button variant="ghost" size="sm" disabled={isSubmitting} onClick={() => removeDraft(draft.id)}>Remove request</Button>
            </article> : <CartLine key={draft.id} draft={draft} timing={timing(draft)} price={draftPrice(draft)} isSubmitting={Boolean(isSubmitting) || !effectiveCanManageActions} onUpdate={updateDraft} onRemove={removeDraft} />)}
          </div>}
          <div className="license-cart-footer">
            {effectiveCanManageActions && <p className="license-console-operational-note">STYRIMP only records requests. A partner administrator orders in Partner Center.</p>}
            {invalidQuantity && <p role="alert">Enter a positive whole number of seats.</p>}
            <CartTotal summary={cartSummary} />
            {drafts.length > 0 ? <Button variant="ghost" size="sm" onClick={() => setDrafts([])} disabled={isSubmitting}>Clear drafts</Button> : null}
            <Button onClick={() => setIsReviewOpen(true)} disabled={cannotSubmit}>Review and submit</Button>
          </div>
        </aside>
      </div>
      {isReviewOpen ? <RequestReviewDialog isSubmitting={Boolean(isSubmitting)} onClose={() => setIsReviewOpen(false)}>
        <div className="modal-header"><div><h2 id="license-review-title" className="modal-title">Review requests</h2><p className="modal-description">Check {drafts.length} item{drafts.length === 1 ? "" : "s"} and add any context for the reviewer.</p></div></div>
        <div className="modal-content">
          <div className="license-draft-list">
            {drafts.map((draft) => <BasketEditor key={draft.id} draft={draft} timing={timing(draft)} price={draftPrice(draft)} isSubmitting={Boolean(isSubmitting) || !effectiveCanManageActions} onUpdate={updateDraft} onRemove={removeDraft} />)}
          </div>
          {notice ? <p className={`notice-banner notice-banner-${notice.tone}`} role={notice.tone === "error" ? "alert" : "status"}>{notice.message}</p> : null}
        </div>
        <div className="modal-footer">
          {invalidQuantity && <p role="alert">Enter a positive whole number of seats.</p>}
          <CartTotal summary={cartSummary} />
          <Button variant="ghost" onClick={() => setIsReviewOpen(false)} disabled={Boolean(isSubmitting)}>Cancel</Button>
          <Button onClick={() => void submitDrafts()} disabled={cannotSubmit}>{isSubmitting ? "Submitting requests..." : mode === "approval_required" ? "Submit for approval" : "Submit requests"}</Button>
        </div>
      </RequestReviewDialog> : null}
    </div>
  )
}
