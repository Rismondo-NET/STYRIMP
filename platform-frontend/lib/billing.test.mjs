import assert from "node:assert/strict"
import test from "node:test"
import { estimateStatus, schedulePrices, count, date, month, money, offerPriceLabel, offerPricePath, offerTotals, parseMarkup, percent } from "./billing.ts"

test("Austria uses local numeric dates, Vienna time and net price precision", () => {
  assert.match(date("2027-01-31T23:30:00Z", true), /01\.02\.2027.*00:30/)
  assert.match(date("2027-07-31T22:30:00Z", true), /01\.08\.2027.*00:30/)
  assert.equal(month("2027-09-01"), "09.2027")
  assert.equal(count(12.5), "12,5")
  assert.match(money(3.1, "EUR"), /3,10/)
  assert.equal(percent(0), "0 %")
  assert.equal(percent(null), "Not set")
})

test("markup accepts decimal comma, zero and explicit clearing", () => {
  assert.equal(parseMarkup(""), null)
  assert.equal(parseMarkup("0"), 0)
  assert.equal(parseMarkup("1,25"), 1.25)
  assert.equal(parseMarkup("1000.00"), 1000)
  for (const invalid of ["-1", "1.234", "1000.01", "NaN", "5e2"]) assert.throws(() => parseMarkup(invalid))
})

test("catalogue prices are asked for one customer and never guessed", () => {
  assert.equal(offerPricePath(null, ["P:1"]), null)
  assert.equal(offerPricePath("a", []), null)
  assert.equal(offerPricePath("a&b", ["P:1", "P:1", "Q:2"]), "/api/v1/customers/a%26b/billing/prices?product=P%3A1&product=Q%3A2")
  const prices = { currency: "EUR", items: [{ product: "P:1", unitPrice: 11.25 }, { product: "Q:2", unitPrice: null }] }
  assert.match(offerPriceLabel(prices, "P:1"), /11,25 per license and month/)
  assert.equal(offerPriceLabel(prices, "Q:2"), "Price on request")
  assert.equal(offerPriceLabel(prices, "R:3"), "Price on request")
  assert.equal(offerPriceLabel(null, "P:1"), "Price unavailable")
})

test("cart totals keep billing periods apart and count items without a price", () => {
  const prices = { currency: "EUR", items: [
    { product: "A:1:P1Y:Monthly", quantity: 10, unitPrice: 2.29 }, { product: "B:1:P1M:Monthly", unitPrice: 5 },
    { product: "A:1:P1Y:Annual", quantity: 2, unitPrice: 27 }, { product: "C:1:P3Y:Triennial", unitPrice: 100 }, { product: "D:1:P1Y:Monthly", unitPrice: null },
  ] }
  const { totals, unpriced } = offerTotals(prices, [
    { product: "A:1:P1Y:Annual", quantity: 2 }, { product: "A:1:P1Y:Monthly", quantity: 10 }, { product: "B:1:P1M:Monthly", quantity: 1 },
    { product: "C:1:P3Y:Triennial", quantity: 1 }, { product: "D:1:P1Y:Monthly", quantity: 3 }, { product: "E:1:P1Y:Monthly", quantity: 1 },
  ])
  assert.equal(totals.length, 3)
  assert.match(totals[0], /27,90 per month/)
  assert.match(totals[1], /54,00 per year/)
  assert.match(totals[2], /100,00 per 3 years/)
  assert.equal(unpriced, 2)
  assert.deepEqual(offerTotals(prices, [{ product: "A:1:P1Y:Monthly", quantity: 0 }]), { totals: [], unpriced: 0 })
})

test("quantity tiers are keyed by both product and seat count, including legacy replies", () => {
  const product = "P:1:P1Y:Monthly"
  const selections = [1, 10, 10, 0].map(quantity => ({ product, quantity }))
  const url = new URL(offerPricePath("customer", selections), "https://example.test")
  assert.deepEqual(url.searchParams.getAll("product"), [product, product])
  assert.deepEqual(url.searchParams.getAll("quantity"), ["1", "10"])
  const prices = { currency: "EUR", items: [{ product, unitPrice: 3 }, { product, quantity: 10, unitPrice: 2 }] }
  assert.match(offerPriceLabel(prices, product, 10), /2,00 per license/)
  assert.match(offerTotals(prices, selections.slice(0, 2)).totals[0], /23,00 per month/)
  assert.equal(offerPriceLabel(prices, product, 9), "Price on request")
  assert.deepEqual(offerTotals(prices, [{ product, quantity: 9 }]), { totals: [], unpriced: 1 })
  assert.equal(offerPricePath("customer", [{ product, quantity: 0 }]), null)
})

test("pricing debounces edits and discards a late response even if the transport ignores abort", async context => {
  context.mock.timers.enable({ apis: ["setTimeout"] })
  const pending = new Map()
  const send = path => new Promise(resolve => pending.set(path, resolve))
  const results = []
  const run = path => schedulePrices(path, prices => results.push(prices), send)
  run("typing")()
  const stop = run("old")
  context.mock.timers.tick(250)
  stop()
  run("current")
  context.mock.timers.tick(250)
  assert.deepEqual([...pending.keys()], ["old", "current"])
  pending.get("current")(Response.json({ items: [2] }))
  pending.get("old")(Response.json({ items: [1] }))
  await new Promise(resolve => setImmediate(resolve))
  assert.deepEqual(results, [{ items: [2] }])
})

test("a cart above the request limit is priced in parts, and a missing part shows no prices", async context => {
  context.mock.timers.enable({ apis: ["setTimeout"] })
  const lines = Array.from({ length: 101 }, (_, index) => ({ product: `P${index}`, quantity: index + 1 }))
  const path = offerPricePath("customer", lines)
  async function load(failed) {
    let result
    const sizes = []
    schedulePrices(path, prices => { result = prices }, async page => {
      const query = new URL(page, "https://example.test").searchParams
      const quantities = query.getAll("quantity")
      sizes.push(quantities.length)
      if (failed && quantities.length === 1) return new Response(null, { status: 503 })
      return Response.json({ currency: "EUR", items: query.getAll("product").map((product, index) => ({ product, quantity: Number(quantities[index]), unitPrice: 1 })) })
    })
    context.mock.timers.tick(250)
    await new Promise(resolve => setImmediate(resolve))
    return { result, sizes }
  }
  const { result, sizes } = await load(false)
  assert.deepEqual(sizes, [100, 1])
  assert.deepEqual(result.items.map(({ product, quantity }) => ({ product, quantity })), lines)
  assert.equal((await load(true)).result, null)
})

test("estimates distinguish never synced, failed and successful reads independently of calculation time", () => {
  const subscriptionsReadAt = "2026-12-27T23:30:00Z"
  assert.match(estimateStatus({ subscriptionsReadAt: null }), /never been synced/)
  assert.match(estimateStatus({ subscriptionsReadAt: null, lastSyncStatus: "failed" }), /failed.*No successful sync/)
  assert.match(estimateStatus({ subscriptionsReadAt, lastSyncStatus: "failed" }), /failed.*28\.12\.2026, 00:30/)
  assert.equal(estimateStatus({ subscriptionsReadAt, lastSyncStatus: "success" }), "Subscriptions last read 28.12.2026, 00:30")
})
