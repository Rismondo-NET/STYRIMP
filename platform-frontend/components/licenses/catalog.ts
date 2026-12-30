import type { LicenseCommerceActionSummary, LicenseSubscriptionSummaryItem } from "@/types/customers"
import type { LicenseBasketDraft } from "./LicenseWorkbench"
import { isDeletedStatus } from "./subscription-status.ts"

export type OwnershipItem = Pick<LicenseSubscriptionSummaryItem, "offerId" | "skuPartNumber" | "friendlyName" | "status" | "quantity" | "isAzurePlan">
export type CatalogTerm = { termDuration: string; billingPlan: string }
export type CatalogOffer = {
  productId: string
  skuId: string
  productTitle: string
  title: string
  description: string
  category: string
  trial: boolean
  terms: CatalogTerm[]
}
export type LicenseCatalog = { market: string; listMonth: string | null; items: CatalogOffer[] }
export type CatalogFilters = { search: string; category: string; trials: boolean; favourites: boolean; sort: "recommended" | "name" }

export const defaultFilters: CatalogFilters = { search: "", category: "", trials: false, favourites: false, sort: "recommended" }
export const pageSize = 50

// Historical requests may have only a retired product ID or a symbolic SKU. These names
// are exclusively for history, never a source of offers, terms or identifiers for the shop.
const historicalNames: Record<string, string> = {
  "CFQ7TTC0LH16": "Exchange Online (Plan 1)",
  "CFQ7TTC0LH1P": "Exchange Online (Plan 2)",
  "CFQ7TTC0LH0J": "Exchange Online Archiving for Exchange Online",
  "CFQ7TTC0LHQ5": "Exchange Online Archiving for Exchange Server",
  "CFQ7TTC0LH0L": "Exchange Online Kiosk",
  "CFQ7TTC0RWPR": "Insider Risk Management Forensic Evidence",
  "CFQ7TTC0HD4F": "IoT Intelligence",
  "CFQ7TTC0QB4T": "M365 F5 eDiscovery and Audit",
  "CFQ7TTC0QB3R": "M365 F5 Information Protection and Governance",
  "CFQ7TTC0QB3G": "M365 F5 Insider Risk Management",
  "CFQ7TTC0LH1G": "Microsoft 365 Apps for business",
  "CFQ7TTC0LGZT": "Microsoft 365 Apps for enterprise",
  "CFQ7TTC0LHSL": "Microsoft 365 Audio Conferencing",
  "CFQ7TTC0LH18": "Microsoft 365 Business Basic",
  "CFQ7TTC0LCHC": "Microsoft 365 Business Premium",
  "CFQ7TTC0LDPB": "Microsoft 365 Business Standard",
  "CFQ7TTBZVWR4": "Microsoft 365 Copilot",
  "CFQ7TTC0LFLX": "Microsoft 365 E3",
  "CFQ7TTC0LFLZ": "Microsoft 365 E5",
  "CFQ7TTC0HD6V": "Microsoft 365 E5 eDiscovery and Audit",
  "CFQ7TTC0HD6T": "Microsoft 365 E5 Information Protection and Governance",
  "CFQ7TTC0HD6S": "Microsoft 365 E5 Insider Risk Management",
  "CFQ7TTC0MBMD": "Microsoft 365 F1",
  "CFQ7TTC0LH05": "Microsoft 365 F3",
  "CFQ7TTC0HC36": "Microsoft 365 International Calling Plan",
  "CFQ7TTC0N8SS": "Microsoft Clipchamp",
  "CFQ7TTC0P4WT": "Microsoft Cloud PKI",
  "CFQ7TTC0LH1F": "Microsoft Copilot Studio",
  "CFQ7TTC0HX56": "Microsoft Defender for Business",
  "CFQ7TTC0QKW2": "Microsoft Defender for Business servers",
  "CFQ7TTC0LHRR": "Microsoft Defender for Cloud Apps",
  "CFQ7TTC0J1GB": "Microsoft Defender for Endpoint P1/F1",
  "MICROSOFT_365_BUSINESS_PREMIUM": "Microsoft 365 Business Premium",
  "MICROSOFT_365_E3": "Microsoft 365 E3",
  "MICROSOFT_365_E5": "Microsoft 365 E5",
  "CFQ7TTC0LFKJ": "Microsoft 365 E5",
  "MICROSOFT_DEFENDER_FOR_BUSINESS": "Microsoft Defender for Business",
  "DEFENDER_BUSINESS": "Microsoft Defender for Business",
  "ENTRA_ID_P1": "Entra ID P1",
  "ENTRA_P1": "Entra ID P1",
  "ENTRA_ID_P2": "Entra ID P2",
  "ENTRA_P2": "Entra ID P2",
  "MICROSOFT_TEAMS_PREMIUM": "Teams Premium",
  "TEAMS_PREMIUM": "Teams Premium",
  "AZURE_PLAN": "Azure Plan",
  "AZURE_SUBSCRIPTION_REQUEST": "Create Azure subscription",
}

const normalized = (value?: string | null) => value?.trim().toUpperCase() ?? ""
const sku = (value?: string | null) => normalized(value).replace(/^0+(?=\d+$)/, "")

export function isAzurePlanSubscription(item: LicenseSubscriptionSummaryItem) {
  return item.isAzurePlan || normalized([item.friendlyName, item.skuPartNumber, item.offerId].join(" ")).includes("AZURE PLAN")
}

export function findCatalogOfferByAction(action: LicenseCommerceActionSummary, catalog: readonly CatalogOffer[] = []) {
  const [offer, offerSku] = normalized(action.targetOfferId).split(":")
  const target = normalized(action.targetSkuId)
  const [first, second] = target.split(":")
  const product = offer || first
  const variant = sku(second || offerSku || first)
  const match = catalog.find(item => item.productId === product && item.skuId === variant)
  if (match) return match
  const title = action.productTitle || historicalNames[target] || catalog.find(item => item.productId === product)?.productTitle
    || historicalNames[product] || (action.actionType === "azure_subscription_create" ? "Create Azure subscription"
      : action.actionType === "azure_plan_create" ? "Azure Plan" : null)
  const identifier = action.targetSkuId || action.targetOfferId
  return title ? { title } : action.actionType === "buy" && identifier ? { title: identifier } : undefined
}

export function resolveCatalogOwnership(offer: CatalogOffer, subscriptions: readonly OwnershipItem[]) {
  let related = false
  for (const sub of subscriptions) {
    if (isDeletedStatus(sub.status)) continue
    const [product, variant] = normalized(sub.offerId).split(":")
    if (product && product !== offer.productId) continue
    const part = normalized(sub.skuPartNumber)
    if ((product && sku(variant || part) === offer.skuId) ||
        (!product && part && part === offer.skuId && !/^\d+$/.test(part)) ||
        (!variant && sub.friendlyName && normalized(sub.friendlyName) === normalized(offer.title))) {
      return { state: "owned" as const }
    }
    if (product) related = true
  }
  return { state: related ? "related" as const : "not_owned" as const }
}

function rank(offer: CatalogOffer, subscriptions: readonly OwnershipItem[]) {
  const ownership = resolveCatalogOwnership(offer, subscriptions)
  if (ownership.state === "owned") return 0
  if (ownership.state === "related") return 1
  return /^(Microsoft|Office) 365 (Business (Basic|Standard|Premium)|[EF][135])\b/i.test(offer.productTitle)
    && offer.category === "Microsoft 365 & Office" ? 2 : 3
}

/**
 * The Favourites filter keeps the normal order and shows a favourite trial even while trials are hidden, so the
 * count beside the filter always matches the list. `favourites` holds offer IDs (`product:sku`).
 */
export function catalogResults(offers: readonly CatalogOffer[], subscriptions: readonly OwnershipItem[],
  filters: CatalogFilters, favourites: ReadonlySet<string> = new Set()) {
  const words = normalized(filters.search).split(/\s+/).filter(Boolean)
  const matches = offers.filter(offer => {
    if (filters.favourites && !favourites.has(offerId(offer))) return false
    if ((!filters.trials && !filters.favourites && offer.trial) || (filters.category && offer.category !== filters.category)) return false
    const text = normalized([offer.title, offer.productTitle, offer.description, offerId(offer)].join(" "))
    return words.every(word => text.includes(word))
  }).map(offer => ({ offer, rank: filters.sort === "name" ? 0 : rank(offer, subscriptions) }))
  matches.sort((a, b) => a.rank - b.rank || a.offer.title.localeCompare(b.offer.title, "en") ||
    offerId(a.offer).localeCompare(offerId(b.offer), "en"))
  return matches.map(row => row.offer)
}

export function catalogBatch(items: readonly CatalogOffer[], index: number) {
  return items.slice(index * pageSize, (index + 1) * pageSize)
}

export const offerId = (offer: CatalogOffer) => `${offer.productId}:${offer.skuId}`
export const termId = (term: CatalogTerm) => `${term.termDuration}:${term.billingPlan}`
export const priceKey = (offer: CatalogOffer, term: CatalogTerm) => `${offerId(offer)}:${termId(term)}`

// Keep term choices per offer and quantities per billing option, even for
// rows that have scrolled out of the table.
export function catalogSelections(items: readonly CatalogOffer[], index: number, terms: Record<string, string>, quantities: Record<string, string>) {
  const rows = catalogBatch(items, index).map(offer => {
    const id = offerId(offer)
    const term = selectedTerm(offer, terms[id])
    const key = priceKey(offer, term)
    return { offer, id, key, term, quantity: quantities[key] ?? "1" }
  })
  const products = rows.filter(row => !row.offer.trial && row.term.termDuration && row.term.billingPlan)
    .map(row => ({ product: row.key, quantity: Number(row.quantity) }))
  return { rows, products }
}

/** The cart keeps the same key as the shop, so both show the same price. */
export function draftPriceKey(draft: LicenseBasketDraft) {
  return draft.source === "catalog" && draft.targetSkuId.includes(":") && draft.termDuration && draft.billingPlan
    ? `${draft.targetSkuId}:${draft.termDuration}:${draft.billingPlan}` : null
}

export function selectedTerm(offer: CatalogOffer, selection?: string) {
  return offer.terms.find(term => termId(term) === selection)
    ?? offer.terms.find(term => term.termDuration === "P1Y" && normalized(term.billingPlan) === "MONTHLY")
    ?? offer.terms[0]
}

export function termLabel(term: CatalogTerm) {
  const duration = term.termDuration === "P1Y" ? "1 year" : term.termDuration === "P3Y" ? "3 years"
    : term.termDuration === "P1M" ? "1 month" : term.termDuration || "Term unavailable"
  const plan = normalized(term.billingPlan)
  if (plan === "MONTHLY" && term.termDuration !== "P1M") return `${duration}, billed monthly`
  if (plan === "ANNUAL") return `${duration}, billed yearly`
  if (plan === "TRIENNIAL") return `${duration}, billed upfront`
  return duration
}

export function buildDraftFromCatalog(offer: CatalogOffer, term: CatalogTerm, quantity: string): LicenseBasketDraft {
  return {
    id: `catalog-${priceKey(offer, term)}`,
    source: "catalog",
    lineKind: "new_product_request",
    title: offer.title,
    subtitle: termLabel(term),
    productTitle: offer.title,
    category: offer.category,
    termDuration: term.termDuration,
    billingPlan: term.billingPlan,
    actionType: "buy",
    partnerCenterSubscriptionId: "",
    requestedQuantity: quantity,
    requestedSeatDelta: "",
    targetOfferId: offer.productId,
    targetSkuId: offerId(offer),
    targetAzureSubscriptionName: "",
    confirmationNote: "",
    sourceStatus: "catalog",
  }
}
