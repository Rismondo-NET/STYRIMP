import test from "node:test"
import assert from "node:assert/strict"
import { cartEstimate, estimateText, readSeatPrices, seatAmount, seatSelection } from "./request-prices.ts"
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
