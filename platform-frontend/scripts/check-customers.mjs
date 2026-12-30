import assert from "node:assert/strict"

export async function checkCustomers({ visit, resize, evaluate, wait }) {
  const calls = 'performance.getEntriesByType("mark").map(e => e.name).filter(n => n.startsWith("/api/v1/admin/customers/"))'
  const rows = 'document.querySelectorAll("tbody tr")'
  const change = (selector, value) => evaluate(`(() => {
    const field = document.querySelector('${selector}')
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field), "value").set.call(field, "${value}")
    field.dispatchEvent(new Event(field.tagName === "SELECT" ? "change" : "input", { bubbles: true }))
  })()`)
  for (const width of [1440, 390]) {
    await resize(width)
    await visit("customers?state=inventory")
    await wait(rows + ".length === 50")
    assert.equal(await evaluate(calls + ".length"), 1)
    await evaluate(rows + "[49].scrollIntoView()")
    await wait(rows + ".length === 100")
    await evaluate("scrollTo(0,0)")
    await change('input[aria-label="Search customers"]', "Company 12")
    await wait(rows + ".length === 5")
    await evaluate('document.querySelector("details:has(select) summary").click()')
    await change("details label:nth-of-type(3) select", "costs")
    await wait(rows + ".length === 3")
    await evaluate('document.querySelector("thead th[aria-sort] button").click()')
    await wait(rows + '[0]?.innerText.includes("124")')
    const requests = (await evaluate(calls)).map(path => new URL(path, "http://preview.invalid").searchParams)
    assert.equal(requests.length, 5)
    assert.ok(requests[1].has("cursor"))
    assert.equal(requests[2].get("search"), "Company 12")
    assert.equal(requests[3].get("module"), "costs")
    assert.equal(requests[4].get("direction"), "desc")
    await evaluate('document.querySelector(".customer-switcher-trigger").click()')
    const options = 'document.querySelectorAll(".customer-switcher-option")'
    await wait(options + ".length === 50")
    await evaluate(options + "[49].scrollIntoView()")
    await wait(options + ".length === 100")
    await change(".customer-switcher-search input", "Company 124")
    await wait(options + '.length === 1 && ' + options + '[0].innerText.includes("124")')
    const picker = (await evaluate(calls)).filter(path => path.includes("/picker?"))
    assert.equal(picker.length, 3)
    assert.match(picker[1], /cursor=/)
    assert.match(picker[2], /search=Company\+124/)
    // The search field is there before the first customers arrive, and what is typed meanwhile stays.
    await evaluate('document.querySelector(".customer-switcher-trigger").click()')
    await wait('!document.querySelector(".customer-switcher-popover")')
    assert.ok(await evaluate(`(async () => {
      document.querySelector(".customer-switcher-trigger").click()
      await new Promise(done => requestAnimationFrame(done))
      return document.activeElement === document.querySelector(".customer-switcher-search input") && !document.querySelector(".customer-switcher-option")
    })()`), "search before the first page")
    await change(".customer-switcher-search input", "Company 117")
    await wait(options + '.length === 1 && ' + options + '[0].innerText.includes("117")')
    assert.equal(await evaluate('document.activeElement.value'), "Company 117")
    // Ctrl K closes the customer menu. Closing the search then returns to the button that opens the menu.
    await evaluate('document.activeElement.dispatchEvent(new KeyboardEvent("keydown", { key: "k", ctrlKey: true, bubbles: true, cancelable: true }))')
    await wait('document.querySelector(".command-dialog").open && !document.querySelector(".customer-switcher-popover")')
    await evaluate('document.querySelector(".command-dismiss").click()')
    await wait('!document.querySelector(".command-dialog").open && document.activeElement === document.querySelector(".customer-switcher-trigger")')
  }
}
