import assert from "node:assert/strict"

export async function checkSubscriptions({ visit, resize, evaluate, wait }) {
  await resize(1280)
  const rows = 'document.querySelectorAll("tbody tr")'
  const field = 'document.querySelector(\'input[aria-label="Search subscriptions"]\')'
  const click = async label => {
    const target = '[...document.querySelectorAll("button")].find(b => b.innerText === "' + label + '")'
    await wait(target)
    await evaluate(target + ".click()")
  }
  for (const audience of ["customer", "admin"]) {
    const path = audience + "-licenses?tab=subscriptions&state=paged&status=all"
    await visit(path)
    await wait(rows + ".length === 50")
    await evaluate(`(() => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(${field}, "Premium")
      ${field}.dispatchEvent(new Event("input", { bubbles: true }))
    })()`)
    await wait('performance.getEntriesByType("mark").some(r => r.name.includes("search=Premium")) && ' + rows + '.length === 50')
    await evaluate('scrollTo(0, document.body.scrollHeight)')
    await wait('document.body.innerText.includes("Retry page")')
    assert.ok(await evaluate(rows + '.length === 50 && ' + field + '.value === "Premium" && location.search.includes("status=all")'))
    await click("Retry page")
    await wait(rows + ".length === 100")
    await evaluate(rows + "[90].cells[2].click()")
    await wait('document.querySelector("dialog[open] h2")?.innerText === "Business Premium 91"')
    await evaluate('[...document.querySelectorAll("dialog[open] button")].find(b => b.innerText === "Request change").click()')
    await wait('document.querySelector("#request-cart").innerText.includes("Business Premium 91")')
    await wait('document.body.innerText.includes("Could not check saved requests")')
    assert.ok(await evaluate('!document.body.innerText.includes("This change is unavailable")'))
    await click("Retry")
    await wait('!document.body.innerText.includes("Could not check saved requests")')
    // Older drafts may have no offer or SKU. Only supplied identifiers must match.
    await evaluate(`(() => {
      const key = Object.keys(localStorage).find(k => k.startsWith("licenses-basket:${audience}:"))
      const drafts = JSON.parse(localStorage.getItem(key))
      drafts[0].targetOfferId = drafts[0].targetSkuId = ""
      localStorage.setItem(key, JSON.stringify(drafts))
    })()`)
    await visit(path)
    await wait(rows + '.length === 50 && document.body.innerText.includes("Could not check saved requests")')
    await click("Retry")
    await wait('document.querySelector("#request-cart").innerText.includes("Business Premium 91") && [...document.querySelectorAll("button")].some(b => b.innerText === "Review and submit" && !b.disabled)')
    assert.ok(await evaluate('!document.querySelector("tbody").innerText.includes("Business Premium 91")'))
    // A newer sync leaves no visible row and the header is old. The saved request is still checked again.
    await evaluate(`(() => {
      const json = Response.json
      Response.json = (data, init) => {
        if (data.items) data = { ...data, items: [], nextCursor: null, syncedAt: "2026-04-20T18:00:00Z" }
        if (data[0]?.id !== "inventory-90") return json(data, init)
        Response.json = json
        return new Promise(resolve => { window.releaseLookup = () => resolve(json([{ ...data[0], quantity: 75 }])) })
      }
      window.dispatchEvent(new Event("focus"))
    })()`)
    await wait('window.releaseLookup && document.body.innerText.includes("Checking saved requests")')
    const disabled = '[...document.querySelectorAll("button")].find(b => b.innerText === "Review and submit").disabled'
    assert.ok(await evaluate(disabled))
    await evaluate("window.releaseLookup()")
    await wait('document.querySelector("#request-cart").innerText.includes("now has 75 seats")')
    assert.ok(await evaluate(disabled))
    await click("Clear drafts")
    await evaluate(`(() => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(${field}, "Premium 125")
      ${field}.dispatchEvent(new Event("input", { bubbles: true }))
    })()`)
    await wait(rows + '.length === 1 && document.querySelector("tbody").innerText.includes("Business Premium 125")')
    await visit(audience + "-licenses?tab=shop&state=paged")
    const unknown = 'document.body.innerText.includes("Could not check which licenses you already have")'
    await wait(unknown + ' && document.querySelector("#license-panel-shop input")')
    await click("Retry")
    await wait("!" + unknown)
  }
  // A finished sync reads the list and the saved requests again. The header keeps its number meanwhile.
  await visit("admin-licenses?tab=subscriptions&state=paged&status=all")
  await wait(rows + ".length === 50")
  await evaluate(rows + "[1].cells[2].click()")
  await wait('document.querySelector("dialog[open]")')
  await evaluate('[...document.querySelectorAll("dialog[open] button")].find(b => b.innerText === "Request change").click()')
  await click("Retry")
  await wait('[...document.querySelectorAll("button")].some(b => b.innerText === "Review and submit" && !b.disabled)')
  await evaluate('performance.clearMarks()')
  await click("Sync now")
  await wait('["/page", "/lookup"].every(part => performance.getEntriesByType("mark").some(r => r.name.includes(part))) && ' + rows + ".length === 50")
  assert.ok(await evaluate('!document.querySelector(".autopilot-stats").innerText.includes("Loading")'))
  await click("Clear drafts")
}
