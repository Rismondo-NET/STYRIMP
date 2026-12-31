import test from "node:test"
import assert from "node:assert/strict"
import { cartEstimate, cartLinePrice, cartSummary, estimateText, readSeatPrices, seatAmount, seatSelection } from "./request-prices.ts"
import { offerAmount } from "./billing.ts"
import { requestBody } from "./license-requests.ts"

const item = { id: "sample", quantity: 8 }
const selection = { subscriptionId: item.id, currentQuantity: 8, quantity: 10 }
const result = { ...selection, billingCycle: "MONTHLY", unitPrice: 3.2 }
const prices = { currency: "EUR", items: [result] }

test("only increases have a tier, and only the extra seats enter the total", () => {
  assert.deepEqual(seatSelection("change_quantity", 10, item), selection)
  for (const action of ["cancel", "suspend", "reactivate", "buy"]) assert.equal(seatSelection(action, 10, item), null)
  for (const n of [0, 7, 8, 8.5, 2 ** 31]) assert.equal(seatSelection("change_quantity", n, item), null)
  for (const patch of [{ quantity: null }, { isAzurePlan: true }, { isUsageBased: true }])
    assert.equal(seatSelection("change_quantity", 10, { ...item, ...patch }), null)
  assert.deepEqual(seatAmount(prices, selection), { currency: "EUR", period: "month", amount: 6.4 })
  assert.equal(seatAmount(prices, { ...selection, quantity: 11 }), null)
  assert.equal(seatAmount(prices, { ...selection, subscriptionId: "other" }), null)
  assert.equal(seatAmount({ ...prices, items: [{ ...result, billingCycle: null }] }, selection), null)
})

test("cart totals group by currency and period and flag even a completely unpriced cart", () => {
  const product = "P:1:P1Y:Monthly"
  const purchase = offerAmount({ currency: "EUR", items: [{ product, unitPrice: 8.6 }] }, { product, quantity: 1 })
  const addition = seatAmount(prices, selection)
  const { totals, warning } = cartEstimate([purchase, addition, { ...addition, currency: "GBP" }, { ...addition, period: "year" }])
  assert.equal(warning, null)
  assert.equal(totals.length, 3)
  assert.match(totals[0], /15,00 per month/)
  assert.match(totals[1], /6,40 per year/)
  assert.match(totals[2], /6,40 per month/)
  assert.equal(cartEstimate([addition, null, null]).warning, "2 of 3 items have no price. The total is incomplete.")
  assert.deepEqual(cartEstimate([null, null]), { totals: [], warning: "2 of 2 items have no price. The total is incomplete." })
  assert.match(cartEstimate([{ ...addition, amount: 0 }]).totals[0], /0,00 per month/)
})

test("saved purchases wait for the catalogue and trials never show a pending or missing price", () => {
  const offer = { product: "P:1:P1Y:Monthly", quantity: 2 }
  const purchase = { kind: "purchase", offer, trial: false, prices: { currency: "EUR", items: [{ ...offer, unitPrice: 7 }] } }
  for (const key of ["trial", "prices"]) {
    const pending = cartLinePrice({ ...purchase, [key]: undefined })
    assert.equal(pending.unit, null)
    assert.equal(pending.total, null)
    assert.equal(pending.loading, true)
    const failed = cartLinePrice({ ...purchase, [key]: null })
    assert.equal(failed.unit, "Price unavailable")
    assert.equal(failed.total, null)
  }
  const trial = cartLinePrice({ ...purchase, trial: true })
  assert.equal(trial.unit, "Free trial")
  assert.equal(trial.total, null)
  assert.equal(cartSummary([trial]), null)
  const missing = cartLinePrice({ ...purchase, prices: { currency: "EUR", items: [{ ...offer, unitPrice: null }] } })
  assert.equal(missing.unit, "Price on request")
  assert.equal(missing.total, null)
  assert.match(cartLinePrice(purchase).total, /14,00 per month/)
})

test("mixed cart distinguishes subscription lookup, price failure and a confirmed missing price", () => {
  const offer = { product: "P:1:P1Y:Monthly", quantity: 2 }
  const purchase = cartLinePrice({ kind: "purchase", trial: false, offer, prices: { currency: "EUR", items: [{ ...offer, unitPrice: 7 }] } })
  const addition = { kind: "subscription", action: "change_quantity", quantity: 10, item, prices }
  for (const key of ["item", "prices"]) {
    const pending = cartLinePrice({ ...addition, [key]: undefined })
    assert.equal(pending.unit, null)
    assert.equal(pending.total, null)
    assert.deepEqual(cartSummary([purchase, pending]), { loading: true, totals: [], warning: null, additions: false })
    const failure = cartLinePrice({ ...addition, [key]: null })
    assert.equal(failure.unit, "Price unavailable")
    assert.equal(failure.total, null)
    const summary = cartSummary([purchase, failure])
    assert.deepEqual(summary.totals, [])
    assert.match(summary.warning, /Could not load prices/)
  }
  const missing = cartLinePrice({ ...addition, prices: { ...prices, items: [{ ...result, unitPrice: null }] } })
  assert.equal(missing.unit, "2 added seats · Price on request")
  const reduction = cartLinePrice({ ...addition, quantity: 7, prices: undefined })
  assert.match(reduction.unit, /No savings/)
  const partial = cartSummary([purchase, missing, reduction])
  assert.match(partial.warning, /1 of 2 items has no price/)
  assert.match(partial.totals[0], /14,00 per month/)
  // No offer or seat count to look up. Reloading would not help, so the known total stays.
  for (const line of [cartLinePrice({ kind: "purchase", trial: false, offer: undefined, prices: undefined }),
    cartLinePrice({ ...addition, item: { ...item, quantity: null } })]) {
    assert.equal(line.unit, "Price on request")
    const known = cartSummary([purchase, line])
    assert.match(known.totals[0], /14,00 per month/)
    assert.match(known.warning, /1 of 2 items has no price/)
  }
  const complete = cartSummary([purchase, cartLinePrice(addition), reduction])
  assert.equal(complete.warning, null)
  assert.match(complete.totals[0], /20,40 per month/)
})

test("subscription prices use bounded customer batches and reject failed or mismatched replies", async () => {
  const signal = new AbortController().signal
  const lines = Array.from({ length: 101 }, (_, index) => ({ ...selection, subscriptionId: String(index) }))
  const sizes = []
  const all = await readSeatPrices("a&b", lines, signal, async (path, init) => {
    assert.equal(path, "/api/v1/customers/a%26b/billing/seat-prices")
    assert.equal(init.cache, "no-store")
    const batch = JSON.parse(init.body)
    sizes.push(batch.length)
    return Response.json({ currency: "EUR", items: batch.map(row => ({ ...result, ...row })) })
  })
  assert.deepEqual(sizes, [100, 1])
  assert.equal(all.items.length, 101)
  for (const response of [new Response(null, { status: 403 }), new Response(null, { status: 503 }),
    Response.json({ ...prices, items: [] }), Response.json({ ...prices, items: [{ ...result, quantity: 11 }] })])
    assert.equal(await readSeatPrices("a", [selection], signal, async () => response), null)
})

test("today's partner figures are labelled and kept out of the submission", () => {
  const quote = { seats: 2, total: 6.4, partnerCost: 5, billingCycle: "MONTHLY", listMonth: "2026-03-01", currency: "EUR" }
  const lines = estimateText(quote, true)
  assert.match(lines[0], /6,40 per month/)
  assert.match(lines[1], /5,00 per month/)
  assert.match(lines[2], /2 added seats · Price list 03.2026/)
  assert.match(lines[3], /list price.*request time.*running term/)
  assert.deepEqual(estimateText({ ...quote, listMonth: null }, false), ["No price list for this month."])
  assert.match(estimateText({ ...quote, total: null }, true)[0], /on request/)
  assert.doesNotMatch(estimateText({ ...quote, seats: 0 }, true).join(" "), /€|per month/)
  const body = requestBody({ actionType: "change_quantity", requestedQuantity: "10", ...quote })
  assert.doesNotMatch(JSON.stringify(body), /price|cost|currency|total|listMonth/i)
})
