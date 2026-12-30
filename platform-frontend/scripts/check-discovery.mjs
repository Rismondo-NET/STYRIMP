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
    await visit("customers/partner-center?state=inventory")
    const failure = 'document.querySelector("[role=alert] button")'
    await wait(rows + " === 50")
    await evaluate("scrollTo(0, document.body.scrollHeight)")
    await wait(rows + " === 100")
    await evaluate("scrollTo(0, document.body.scrollHeight)")
    await wait(failure)
    assert.equal(await evaluate(rows), 100, "A failed page keeps the loaded rows")
    await evaluate(failure + ".click()")
    await wait(rows + " === 125")
    await evaluate(`(() => {
      const field = document.querySelector('input[type=search]')
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, "expired")
      field.dispatchEvent(new Event("input", { bubbles: true }))
    })()`)
    await wait('document.body.innerText.includes("This list has expired")')
    assert.equal(await evaluate('document.querySelector("input[type=search]").value'), "expired", "The search stays usable")
    await evaluate(failure + ".click()")
    await wait('document.body.innerText.includes("No customers match")')
    const reads = (await evaluate(calls)).map(path => new URL(path, "http://preview.invalid").searchParams)
    assert.deepEqual(reads.map(q => q.has("readAt")), [false, true, true, true, true, false], "Only an expired list starts a new read")
    await visit("customers?add=1&state=inventory")
    const list = 'document.querySelector("dialog[open] ul.customer-discovery")'
    const article = 'document.querySelector("dialog[open] article")'
    const retry = 'document.querySelector("dialog[open] [role=alert] button")'
    const loaded = n => `${list}?.querySelectorAll(":scope > li").length === ${n} && ${article}.innerText.includes("${n} of 125 customers loaded")`
    await wait(loaded(50))
    assert.equal(await evaluate(list + ".ariaLabel"), "Partner Center customers")
    for (const result of [loaded(100), retry]) {
      await evaluate(`${article}.scrollTop = ${article}.scrollHeight - ${article}.clientHeight - 80`)
      await wait(result)
    }
    assert.ok(await evaluate(loaded(100)), "A failed page leaves the count and customers intact")
    await evaluate(`${retry}.focus(); ${retry}.click()`)
    await wait(loaded(125))
    assert.ok(await evaluate(`${list}.children[100].contains(document.activeElement) && ${article}.innerText.includes("End of results.")`))
    assert.deepEqual((await evaluate(calls)).map(path => new URL(path, "http://preview.invalid").searchParams.get("cursor")), [null, "50", "100", "100"])
  }
}
