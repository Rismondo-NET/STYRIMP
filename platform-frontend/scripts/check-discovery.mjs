import assert from "node:assert/strict"

export async function checkDiscovery({ visit, resize, evaluate, wait }) {
  const calls = 'performance.getEntriesByType("mark").map(m => m.name).filter(name => name.startsWith("/api/v1/admin/customers/partner-center"))'
  const rows = 'document.querySelectorAll("tbody tr").length'
  for (const width of [1440, 390]) {
    await resize(width)
    await visit("customers/partner-center?state=inventory")
    await wait(rows + " === 50")
    await evaluate("scrollTo(0, document.body.scrollHeight)")
    await wait(rows + " === 100")
    await evaluate('scrollTo(0, 0); document.querySelector("thead th button").click()')
    await wait(rows + ' === 50 && document.querySelector("tbody").innerText.includes("Company 124")')
    await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText.startsWith("Not in STYRIMP")).click()')
    await wait(rows + ' === 50 && document.querySelector("tbody").innerText.includes("Company 123") && !document.querySelector("tbody").innerText.includes("Company 124")')
    await evaluate(`(() => {
      const field = document.querySelector('input[type=search]')
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, "Company 002")
      field.dispatchEvent(new Event("input", { bubbles: true }))
    })()`)
    await wait(rows + " === 1")
    await evaluate('window.dispatchEvent(new Event("focus")); document.querySelector("tbody button[aria-haspopup=dialog]").click()')
    await wait('document.querySelector("dialog[open]")?.innerText.includes("Adding a customer")')
    const requests = (await evaluate(calls)).map(path => new URL(path, "http://preview.invalid"))
    assert.equal(requests.length, 5)
    assert.ok(requests.every(url => url.pathname.endsWith("/page")))
    assert.ok(requests.slice(1).every(url => url.searchParams.has("readAt")))
    assert.equal(requests[1].searchParams.get("cursor"), "50")
    assert.equal(requests[2].searchParams.get("direction"), "desc")
    assert.equal(requests[3].searchParams.get("view"), "other")
    assert.equal(requests[4].searchParams.get("search"), "Company 002")
    await visit("customers?add=1&state=inventory")
    await wait('document.querySelectorAll(".customer-discovery > div").length === 50')
    await evaluate('document.querySelector(".customer-discovery > button").click()')
    await wait('document.querySelectorAll(".customer-discovery > div").length === 100')
    assert.equal((await evaluate(calls)).length, 2)
  }
}
