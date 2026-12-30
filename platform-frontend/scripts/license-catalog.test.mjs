import test from "node:test"
import assert from "node:assert/strict"
import { buildDraftFromCatalog, catalogResults, catalogBatch, catalogSelections, defaultFilters, draftPriceKey, findCatalogOfferByAction, priceKey, selectedTerm, termLabel } from "../components/licenses/catalog.ts"
import { productIcon } from "../components/licenses/product-icons.ts"
import { currentPrices, offerPriceLabel, offerPricePath } from "../lib/billing.ts"
import { submitLicenseRequests } from "../lib/license-requests.ts"

const terms = [
  { termDuration: "P1M", billingPlan: "Monthly" },
  { termDuration: "P1Y", billingPlan: "Monthly" },
  { termDuration: "P3Y", billingPlan: "Annual" },
]
const offer = {
  productId: "FICT", skuId: "1", productTitle: "Fictional cloud", title: "Signals", category: "Other",
  description: "Search the daily inventory", trial: false, terms,
}
const page = (items, changes = {}, index = 1, subs = []) => {
  const results = catalogResults(items, subs, { ...defaultFilters, ...changes })
  return { total: results.length, items: catalogBatch(results, index - 1) }
}

test("search includes SKU and product names, description and identifiers, with trials opt-in", () => {
  const items = [offer, { ...offer, trial: true, skuId: "2" }]
  for (const search of ["signals", "Fictional", "INVENTORY", "ficT:1", "signals cloud"]) {
    assert.deepEqual(page(items, { search }).items, [offer])
  }
  assert.equal(page(items, { category: "Other", trials: true }).total, 2)
  assert.equal(page(items, { category: "Security & identity" }).total, 0)
  assert.equal(page(items, { search: "FICT:2" }).total, 0)
  assert.equal(page(items, { search: "FICT:2", trials: true }).total, 1)
})

test("only the current page needs price keys, even for a large list", () => {
  const catalog = Array.from({ length: 491 }, (_, i) => ({ ...offer, productId: `P${i}` }))
  const first = page(catalog)
  assert.equal(first.total, 491)
  assert.equal(first.items.length, 50)
  const last = page(catalog, {}, 10)
  const batches = Array.from({ length: 10 }, (_, index) => page(catalog, {}, index + 1).items)
  assert.deepEqual(batches.flat(), catalogResults(catalog, [], defaultFilters))
  assert.equal(last.items.length, 41)
  const keys = last.items.map(item => priceKey(item, selectedTerm(item)))
  const url = new URL(offerPricePath("customer", keys), "https://example.test")
  assert.deepEqual(url.searchParams.getAll("product"), keys)
  assert.equal(keys.some(key => first.items.some(item => key === priceKey(item, terms[1]))), false)
})

test("rebuilding a catalogue page restores each billing option and prices only that batch", () => {
  const first = Array.from({ length: 50 }, (_, i) => ({ ...offer, productId: `P${i}` }))
  const items = [...first, offer, { ...offer, skuId: "2", trial: true }]
  const quantities = { "FICT:1:P1M:Monthly": "11", "FICT:1:P1Y:Monthly": "4" }
  const monthly = catalogSelections(items, 1, { "FICT:1": "P1M:Monthly" }, quantities)
  assert.deepEqual(monthly.rows.map(row => [row.id, row.quantity]), [["FICT:1", "11"], ["FICT:2", "1"]])
  assert.deepEqual(monthly.products, [{ product: "FICT:1:P1M:Monthly", quantity: 11 }])
  assert.equal(catalogSelections(items, 0, {}, quantities).products.length, 50)
  assert.deepEqual(catalogSelections(items, 1, {}, quantities).products, [{ product: "FICT:1:P1Y:Monthly", quantity: 4 }])
})

test("recommendations use the exact product and normalized SKU before other variants and core suites", () => {
  const suite = { ...offer, title: "Microsoft 365 E3", productTitle: "Microsoft 365 E3", productId: "SUITE", category: "Microsoft 365 & Office" }
  const other = { ...offer, title: "AAA", productId: "NEW" }
  const related = { ...offer, title: "Basic", skuId: "10" }
  const subs = [{ offerId: "FICT:0001:AV", status: "active" }]
  const catalog = [related, suite, other, offer]
  assert.deepEqual(page(catalog, {}, 1, subs).items, [offer, related, suite, other])
  assert.deepEqual(page(catalog, { sort: "name" }, 1, subs).items, [other, related, suite, offer])
  assert.equal(page(catalog, {}, 1, [{ ...subs[0], status: "deleted" }]).items[0], suite)
})

test("the selected term determines price, cart identity and submitted fields", async () => {
  assert.deepEqual(terms.map(termLabel), ["1 month", "1 year, billed monthly", "3 years, billed yearly"])
  assert.equal(selectedTerm(offer), terms[1])
  assert.equal(selectedTerm(offer, "P3Y:Annual"), terms[2])
  const drafts = terms.map(term => buildDraftFromCatalog(offer, term, "1"))
  assert.equal(new Set(drafts.map(draft => draft.id)).size, 3)
  const sent = []
  await submitLicenseRequests("/actions", drafts, async (_, init) => {
    sent.push(JSON.parse(init.body))
    return { ok: true, json: async () => ({ id: "submitted", actionType: "buy", status: "submitted" }) }
  })
  for (const [i, body] of sent.entries()) {
    assert.equal(body.targetOfferId, "FICT")
    assert.equal(body.targetSkuId, "FICT:1")
    assert.equal(body.requestedQuantity, 1)
    assert.equal(body.productTitle, "Signals")
    assert.equal(body.termDuration, terms[i].termDuration)
    assert.equal(body.billingPlan, terms[i].billingPlan)
  }
  assert.equal(sent.length, 3)
  const product = priceKey(offer, terms[2])
  assert.equal(product, "FICT:1:P3Y:Annual")
  assert.match(offerPriceLabel({ currency: "EUR", items: [{ product, unitPrice: 42 }] }, product), /42,00 per license and year/)
  assert.equal(draftPriceKey(drafts[2]), product)
  assert.equal(draftPriceKey({ ...drafts[2], source: "subscription" }), null)
  assert.equal(draftPriceKey({ ...drafts[2], termDuration: undefined }), null)
})

test("request history recognizes padded SKUs, past Partner Center IDs and the old symbolic SKUs", () => {
  const title = action => findCatalogOfferByAction(action, [offer])?.title
  assert.equal(title({ targetOfferId: "FICT:0001:AV", targetSkuId: "0001" }), "Signals")
  assert.equal(title({ targetOfferId: "FICT", targetSkuId: "FICT:1" }), "Signals")
  assert.equal(title({ targetOfferId: "CFQ7TTC0LH18:0001:AV" }), "Microsoft 365 Business Basic")
  assert.equal(title({ targetOfferId: "CFQ7TTC0LH18", targetSkuId: "MICROSOFT_365_BUSINESS_PREMIUM" }), "Microsoft 365 Business Premium")
  assert.equal(title({ targetOfferId: "GONE", productTitle: "Saved name" }), "Saved name")
  assert.equal(title({ actionType: "buy", targetOfferId: "GONE" }), "GONE")
})

test("product functions take priority over suites and categories", () => {
  assert.equal(productIcon("Exchange Online (Plan 1)"), "mail")
  assert.equal(productIcon("eCommerce", "Dynamics 365"), "business")
  assert.equal(productIcon("Unknown", "Security & identity"), "security")
  assert.equal(productIcon("Unknown"), "other")
  assert.equal(productIcon("Visio Plan 2"), "diagrams")
  assert.equal(productIcon("Azure AI Vision"), "cloud")
  assert.equal(productIcon("Provisioning Service"), "other")
  assert.equal(productIcon("Microsoft 365 E5 Security"), "security")
  assert.equal(productIcon("Microsoft 365 E5 Compliance", "Security & identity"), "security")
  assert.equal(productIcon("Windows 10 Extended Security Updates"), "desktop")
  assert.equal(productIcon("Azure Virtual Desktop"), "desktop")
  assert.equal(productIcon("Dynamics 365 Project Operations"), "business")
  assert.equal(productIcon("Microsoft 365 Copilot"), "assistant")
  assert.equal(productIcon("Microsoft 365 Business Basic (no Teams)"), "office")
  assert.equal(productIcon("Microsoft 365 E5 without Audio Conferencing"), "office")
  assert.equal(productIcon("Microsoft 365 Business Basic and Microsoft 365 Copilot Business"), "office")
  assert.equal(productIcon("Microsoft Defender for Office 365"), "security")
  assert.equal(productIcon("MICROSOFT_TEAMS_PREMIUM"), "chat")
})

test("an answer for another order, term, quantity or customer never prices a row", () => {
  const two = { ...offer, skuId: "2" }
  const path = (items, terms = {}, quantities = {}, customer = "one") => offerPricePath(customer, catalogSelections(items, 0, terms, quantities).products)
  const quote = { path: path([offer, two]), prices: { currency: "EUR", items: [] } }
  assert.equal(currentPrices(quote, path([offer, two])), quote.prices)
  assert.equal(currentPrices({ ...quote, prices: null }, quote.path), null)
  for (const other of [path([two, offer]), path([offer]), path([offer, two], { "FICT:1": "P1M:Monthly" }),
    path([offer, two], {}, { "FICT:1:P1Y:Monthly": "2" }), path([offer, two], {}, {}, "two"), null])
    assert.equal(currentPrices(quote, other), undefined)
  assert.equal(currentPrices(undefined, quote.path), undefined)
})
