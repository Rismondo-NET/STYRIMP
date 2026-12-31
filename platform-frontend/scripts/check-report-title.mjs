import assert from "node:assert/strict"
import { setTimeout as delay } from "node:timers/promises"
import { withChrome } from "./console-browser.mjs"

// Next can replace the title after hydration. Verify the settled document, including the
// number of title elements after a client-side round trip, against the production build.
export async function checkReportTitle(origin, id, tenant, cookie, state) {
  let reads = 0, status = 200
  const name = "Example GmbH"
  const customer = { id, name, tenantId: tenant, status: "active", allowedModules: [], disabledModules: [],
    autopilotPartnerCenterDeviceCount: 0, autopilotPartnerCenterSyncEligibleDeviceCount: 0, licensesCommerceMode: "approval_required" }
  state.report = (url, send) => {
    if (url.pathname === "/api/admin/customers/" + id) send(200, { customer, users: [], tags: [] })
    else if (url.pathname === "/api/v1/admin/customer-sign-in") send(200, { customers: [] })
    else if (url.pathname === `/api/v1/admin/customers/${id}/service-report`) {
      reads++
      const month = url.searchParams.get("month")
      send(status, { customer: name, month, asOf: new Date().toISOString(),
        licenses: { items: [{ name: "Enterprise Productivity Subscription", quantity: 300, cycle: "Monthly",
          autoRenew: false, termEnd: "2099-12-10", sellingPrice: 12435.67, currency: "EUR" }], showPrices: true } })
    } else return false
    return true
  }
  await withChrome(origin, async open => {
    const { send, evaluate, wait, resize } = await open()
    await send("Network.setCookie", { ...cookie, url: origin, httpOnly: true })
    const detail = `/msp/customer?customerId=${id}`
    const report = `/msp/customer/report?customerId=${id}`
    const load = async path => {
      await evaluate("window.previousPage = true")
      await send("Page.navigate", { url: origin + path })
      await wait('!window.previousPage && document.readyState === "complete"')
    }
    const observed = [], expectedTitles = []
    const check = async (label, expected, count) => {
      await delay(400)
      const titles = await evaluate('[...document.querySelectorAll("title")].filter(t => t instanceof HTMLTitleElement).map(t => t.textContent)')
      observed.push({ label, titles, title: await evaluate("document.title") })
      expectedTitles.push({ label, titles: [expected], title: expected })
      assert.equal(reads, count, label + " must read once per render")
    }
    const title = month => name + " - Service report " + month
    const button = text => `[...document.querySelectorAll("button")].find(b => b.textContent === ${JSON.stringify(text)})`
    const ready = 'document.querySelector("article h1") && document.readyState === "complete"'
    await load(report)
    await wait(ready)
    const month = await evaluate('document.querySelector("select").value')
    await check("full load", title(month), 1)
    for (const width of [390, 690, 761, 820, 900, 1100]) {
      await resize(width)
      assert.ok(await evaluate("document.documentElement.scrollWidth <= innerWidth"), width + "px overflow")
      assert.ok(await evaluate(`(() => {
        const name = document.querySelector("article tbody td div").firstChild
        const range = document.createRange()
        return [...name.textContent.matchAll(/\\S+/g)].every(word => {
          range.setStart(name, word.index)
          range.setEnd(name, word.index + word[0].length)
          return range.getClientRects().length === 1
        })
      })()`), width + "px split a subscription name inside a word")
    }
    const earlier = await evaluate(`(() => {
      const field = document.querySelector("select")
      field.selectedIndex = 1
      field.dispatchEvent(new Event("change", { bubbles: true }))
      return field.value
    })()`)
    await wait(button("Preview report"))
    await evaluate(button("Preview report") + ".click()")
    await wait(ready + ' && location.search.includes("month=' + earlier + '")')
    await check("Preview report", title(earlier), 2)
    await evaluate('window.previousPage = true')
    await evaluate(button("Refresh report") + ".click()")
    await wait("!window.previousPage && " + ready)
    await check("Refresh report", title(earlier), 3)
    await load(detail)
    await wait(button("Preview report"))
    await check("customer page", "Customer · STYRIMP", 3)
    await evaluate("window.inApp = true")
    await evaluate(button("Preview report") + ".click()")
    await wait(ready)
    assert.equal(await evaluate("window.inApp"), true)
    await check("in-app navigation", title(month), 4)
    await evaluate("history.back()")
    await wait(button("Preview report"))
    await check("Back", "Customer · STYRIMP", 4)
    for (status of [403, 503]) {
      await load(report)
      await wait('document.querySelector("main [role=alert]")')
      await check("error " + status, "Service report · STYRIMP", status === 403 ? 5 : 6)
    }
    assert.deepEqual(observed, expectedTitles)
  })
}
