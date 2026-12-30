import test from "node:test"
import assert from "node:assert/strict"
import { setTimeout as delay } from "node:timers/promises"
import { answerFor, failureMessage, favouriteKey, FavouriteSync, favouritesPath, liveFavourites, removalFailure, removalNotice, removeAll } from "../components/licenses/favourites.ts"
import { catalogResults, defaultFilters } from "../components/licenses/catalog.ts"

const e3 = { productId: "PRODUCT", skuId: "1" }
const e5 = { productId: "PRODUCT", skuId: "2" }

// A save that waits a moment and records what the server would have received, in order.
function server({ fail = () => false, wait = 5 } = {}) {
  const calls = []
  const saved = new Set()
  return {
    calls, saved,
    async save(ref, favourite) {
      calls.push([favouriteKey(ref), favourite])
      await delay(wait)
      if (fail(ref, favourite)) return { ok: false }
      if (favourite) saved.add(favouriteKey(ref))
      else saved.delete(favouriteKey(ref))
      return { ok: true }
    },
  }
}
const idle = () => delay(40)

test("a change shows at once and the server ends on the same state", async () => {
  const api = server()
  api.saved.add("PRODUCT:2")
  const seen = []
  const sync = new FavouriteSync([e5], api.save, change => seen.push([...change.favourites]))
  sync.toggle(e3)
  assert.deepEqual(seen.at(-1), ["PRODUCT:2", "PRODUCT:1"])
  assert.ok(sync.favourites.has("PRODUCT:1"))
  await idle()
  assert.deepEqual([...api.saved].sort(), ["PRODUCT:1", "PRODUCT:2"])
  sync.toggle(e5)
  assert.ok(!sync.favourites.has("PRODUCT:2"))
  await idle()
  assert.deepEqual([...api.saved], ["PRODUCT:1"])
})

test("a quick double or triple click ends in the state the person sees", async () => {
  for (const [clicks, shown] of [[2, false], [3, true], [4, false], [5, true]]) {
    const api = server()
    const sync = new FavouriteSync([], api.save, () => {})
    for (let i = 0; i < clicks; i++) sync.toggle(e3)
    assert.equal(sync.favourites.has("PRODUCT:1"), shown, clicks + " clicks on screen")
    await idle()
    assert.equal(api.saved.has("PRODUCT:1"), shown, clicks + " clicks on the server")
    assert.equal(sync.favourites.has("PRODUCT:1"), shown)
    // Writes for one offer never overlap, so the server cannot see them out of order.
    assert.ok(api.calls.length <= 2, JSON.stringify(api.calls))
  }
})

test("writes for different offers do not wait for each other", async () => {
  const api = server({ wait: 20 })
  const sync = new FavouriteSync([], api.save, () => {})
  sync.toggle(e3)
  sync.toggle(e5)
  assert.deepEqual(api.calls.map(call => call[0]), ["PRODUCT:1", "PRODUCT:2"])
  await delay(60)
  assert.equal(api.saved.size, 2)
})

test("a failed save puts the offer back and says which change failed", async () => {
  const api = server({ fail: () => true })
  const seen = []
  const sync = new FavouriteSync([e5], api.save, change => seen.push(change))
  sync.toggle(e3)
  sync.toggle(e5)
  assert.ok(sync.favourites.has("PRODUCT:1") && !sync.favourites.has("PRODUCT:2"))
  await idle()
  assert.ok(!sync.favourites.has("PRODUCT:1") && sync.favourites.has("PRODUCT:2"))
  const failures = seen.filter(change => change.failure).map(change => [favouriteKey(change.failure.ref), change.failure.favourite])
  assert.deepEqual(failures.sort(), [["PRODUCT:1", true], ["PRODUCT:2", false]])
  assert.equal(api.saved.size, 0)
})

test("an offer that failed once can be changed again", async () => {
  let failing = true
  const api = server({ fail: () => failing })
  const sync = new FavouriteSync([], api.save, () => {})
  sync.toggle(e3)
  await idle()
  assert.ok(!sync.favourites.has("PRODUCT:1"))
  failing = false
  sync.toggle(e3)
  await idle()
  assert.ok(sync.favourites.has("PRODUCT:1") && api.saved.has("PRODUCT:1"))
})

test("after the customer changes no answer shows and no new choice is taken", async () => {
  const api = server({ wait: 20 })
  const seen = []
  const sync = new FavouriteSync([], api.save, change => seen.push(change))
  sync.toggle(e3)
  const before = seen.length
  sync.dispose()
  // The person flips back and forth while the old answer is still on its way.
  sync.toggle(e3)
  sync.toggle(e5)
  await delay(80)
  assert.equal(seen.length, before)
  assert.deepEqual(api.calls, [["PRODUCT:1", true]])
  const failing = new FavouriteSync([], server({ fail: () => true }).save, change => seen.push(change))
  failing.toggle(e3)
  failing.dispose()
  await idle()
  assert.equal(seen.length, before + 1, "only the immediate change of the second list")
})

test("the last choice is still saved for its own customer after another one is opened", async () => {
  const api = server({ wait: 20 })
  const seen = []
  const sync = new FavouriteSync([], api.save, change => seen.push(change))
  sync.toggle(e3)
  sync.toggle(e3)
  const before = seen.length
  sync.dispose()
  await delay(80)
  assert.deepEqual(api.calls, [["PRODUCT:1", true], ["PRODUCT:1", false]])
  assert.ok(!api.saved.has("PRODUCT:1"))
  assert.equal(seen.length, before)
})

test("a save that throws counts as a failed save", async () => {
  const seen = []
  const sync = new FavouriteSync([], async () => { throw new Error("offline") }, change => seen.push(change))
  sync.toggle(e3)
  await idle()
  assert.ok(!sync.favourites.has("PRODUCT:1"))
  assert.equal(seen.at(-1).failure.favourite, true)
})

test("the shop and partner console use their own routes for one customer", () => {
  assert.equal(favouritesPath("customer", "a b"), "/api/v1/customers/a%20b/licenses/favourites")
  assert.equal(favouritesPath("admin", "id"), "/api/v1/admin/customers/id/licenses/favourites")
})

function reply(status, body) {
  return { ok: status >= 200 && status < 300, status, json: async () => { if (body === undefined) throw new SyntaxError(); return body } }
}

test("the list is read and refused when the answer is not what the server promises", async () => {
  const read = async body => liveFavourites("/x", async () => reply(200, body)).load(new AbortController().signal)
  assert.deepEqual(await read({ items: [e3] }), [e3])
  assert.deepEqual(await read({ items: [] }), [])
  for (const bad of [{}, null, [], { items: "x" }, { items: [{ productId: "P" }] }, { items: [e3, 4] }]) assert.equal(await read(bad), null)
  assert.equal(await liveFavourites("/x", async () => reply(503, { message: "x" })).load(new AbortController().signal), null)
  assert.equal(await liveFavourites("/x", async () => { throw new Error("offline") }).load(new AbortController().signal), null)
})

test("offers that left the price list are read from their own view and refused when the answer is wrong", async () => {
  const asked = []
  const transport = liveFavourites("/api/v1/customers/c/licenses/favourites", async path => { asked.push(path); return reply(200, { items: [e5] }) })
  assert.deepEqual(await transport.loadUnavailable(new AbortController().signal), [e5])
  assert.deepEqual(asked, ["/api/v1/customers/c/licenses/favourites?view=unavailable"])
  assert.equal(await liveFavourites("/x", async () => reply(503, { message: "x" })).loadUnavailable(new AbortController().signal), null)
  assert.equal(await liveFavourites("/x", async () => reply(200, { items: [e5, 4] })).loadUnavailable(new AbortController().signal), null)
  assert.equal(await liveFavourites("/x", async () => { throw new Error("offline") }).loadUnavailable(new AbortController().signal), null)
})

test("a change sends one offer and nothing about the person", async () => {
  const sent = []
  const transport = liveFavourites("/api/v1/customers/c/licenses/favourites", async (path, init) => {
    sent.push([path, init.method, JSON.parse(init.body)])
    return reply(200, {})
  })
  assert.deepEqual(await transport.save(e3, true), { ok: true })
  assert.deepEqual(await transport.save(e3, false), { ok: true })
  assert.deepEqual(sent, [
    ["/api/v1/customers/c/licenses/favourites", "PUT", e3],
    ["/api/v1/customers/c/licenses/favourites", "DELETE", e3],
  ])
})

test("only a plain message from a refused change is shown", async () => {
  const save = async (status, body) => liveFavourites("/x", async () => reply(status, body)).save(e3, true)
  assert.deepEqual(await save(409, { message: "You can keep up to 200 favourites for a customer." }), { ok: false, message: "You can keep up to 200 favourites for a customer." })
  assert.deepEqual(await save(400, { message: "x".repeat(301) }), { ok: false })
  assert.deepEqual(await save(409, undefined), { ok: false })
  assert.deepEqual(await save(500, { message: "Stack trace at Foo.Bar" }), { ok: false })
  assert.deepEqual(await liveFavourites("/x", async () => { throw new Error("offline") }).save(e3, true), { ok: false })
  assert.match(failureMessage("Microsoft 365 E3", true), /^Could not add Microsoft 365 E3 to favourites\. Your list is unchanged\. Try again\.$/)
  assert.match(failureMessage("Microsoft 365 E3", false), /Could not remove Microsoft 365 E3 from favourites/)
  assert.equal(failureMessage("X", true, "Plain."), "Plain.")
})

const offer = (skuId, title, trial = false) => ({ productId: "PRODUCT", skuId, productTitle: "Product", title, category: "Other", description: "", trial, terms: [] })

test("the Favourites filter keeps the normal order, composes with the other filters and shows a favourite trial", () => {
  const items = [offer("1", "Charlie"), offer("2", "Alpha"), offer("3", "Bravo", true), offer("4", "Delta")]
  const marked = new Set(["PRODUCT:4", "PRODUCT:3", "PRODUCT:1"])
  const titles = filters => catalogResults(items, [], { ...defaultFilters, ...filters }, marked).map(item => item.title)
  assert.deepEqual(titles({}), ["Alpha", "Charlie", "Delta"])
  assert.deepEqual(titles({ favourites: true }), ["Bravo", "Charlie", "Delta"])
  assert.deepEqual(titles({ favourites: true, sort: "name" }), ["Bravo", "Charlie", "Delta"])
  assert.deepEqual(titles({ favourites: true, search: "char" }), ["Charlie"])
  assert.deepEqual(titles({ favourites: true, category: "Elsewhere" }), [])
  assert.deepEqual(catalogResults(items, [], { ...defaultFilters, favourites: true }), [])
  // Without the filter nothing about favourites changes the list.
  assert.deepEqual(catalogResults(items, [], defaultFilters, marked), catalogResults(items, [], defaultFilters))
})

test("an answer for another customer or an earlier attempt is never used", () => {
  const answer = { scope: "customer:a", attempt: 0, favourites: new Set(["PRODUCT:1"]) }
  assert.equal(answerFor(answer, "customer:a", 0), answer)
  assert.equal(answerFor(answer, "customer:b", 0), undefined)
  assert.equal(answerFor(answer, "admin:a", 0), undefined)
  assert.equal(answerFor(answer, "customer:a", 1), undefined)
  assert.equal(answerFor(answer, null, 0), undefined)
  assert.equal(answerFor(undefined, "customer:a", 0), undefined)
})

test("a run of removals collects every failure and reports once", async () => {
  const refs = [e3, e5, { productId: "PRODUCT", skuId: "3" }]
  const saved = []
  // The first fails, the second works. A later success must not hide the earlier failure.
  const result = await removeAll(async ref => { saved.push(favouriteKey(ref)); return ref === e3 ? { ok: false, message: "Try later." } : { ok: true } }, refs, ref => saved.push("done " + favouriteKey(ref)))
  assert.deepEqual(result.removed, [e5, refs[2]])
  assert.deepEqual(result.failed, [e3])
  assert.deepEqual(saved, ["PRODUCT:1", "PRODUCT:2", "done PRODUCT:2", "PRODUCT:3", "done PRODUCT:3"])
  assert.equal(removalFailure(result), "Removed 2 of 3. The other one is still saved. Try again. Try later.")
  // A save that throws counts as a failure and the run goes on.
  const thrown = await removeAll(async ref => { if (ref === e3) throw new Error("offline"); return { ok: true } }, [e3, e5])
  assert.deepEqual([thrown.removed.length, thrown.failed.length], [1, 1])
})

test("the sentence after a run never says the list is unchanged when something was removed", () => {
  const some = { removed: [e3], failed: [e5, e5], message: undefined }
  assert.equal(removalFailure(some), "Removed 1 of 3. The other 2 are still saved. Try again.")
  assert.ok(!removalFailure(some).includes("unchanged"))
  assert.equal(removalFailure({ removed: [], failed: [e3, e5] }), "Could not remove either of the two favourites. Your list is unchanged. Try again.")
  assert.equal(removalFailure({ removed: [], failed: [e3, e5, e5] }), "Could not remove any of the 3 favourites. Your list is unchanged. Try again.")
  // One entry keeps the plain message of the server, or the usual sentence when there is none.
  assert.equal(removalFailure({ removed: [], failed: [e3], message: "Not now." }), "Not now.")
  assert.equal(removalFailure({ removed: [], failed: [e3] }), undefined)
  assert.equal(removalFailure({ removed: [e3, e5], failed: [] }), undefined)
  assert.equal(removalNotice(1), "Removed from favourites.")
  assert.equal(removalNotice(3), "Removed 3 favourites.")
})
