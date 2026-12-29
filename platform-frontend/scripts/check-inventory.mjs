import assert from "node:assert/strict"

export async function checkInventory({ visit, resize, evaluate, wait, send }) {
  const page = "admin-licenses?tab=subscriptions&state=inventory"
  const rows = 'document.querySelectorAll("tbody tr")'
  const first = rows + "[0]"
  const count = n => wait(rows + ".length === " + n)
  const click = selector => evaluate(`document.querySelector('${selector}').click()`)
  const button = async (name, inside = "") => {
    const target = `[...document.querySelectorAll("${inside}button")].find(b => b.innerText.startsWith("${name}"))`
    await wait(target)
    await evaluate(target + ".click()")
  }
  const change = (selector, value) => evaluate(`(() => {
    const field = document.querySelector('${selector}')
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field), "value").set.call(field, "${value}")
    field.dispatchEvent(new Event(field.tagName === "SELECT" ? "change" : "input", { bubbles: true }))
  })()`)
  await resize(1280)
  await visit(page)
  // Before the width is known, the page must not draw every field below the name.
  const [status, html] = await evaluate("fetch(location.href).then(async response => [response.status, await response.text()])")
  assert.equal(status, 200)
  assert.ok(!html.includes("<tbody"))
  await count(50)
  await button("Seats / units")
  await wait(`${first}.querySelector("small").textContent === "BUSINESS_1"`)
  for (const n of [100, 125]) {
    await evaluate(`${rows}[${n === 100 ? 49 : 99}].scrollIntoView()`)
    await count(n)
    assert.equal(await evaluate(`new Set(Array.from(${rows}, r => r.querySelector("small").textContent)).size`), n)
  }
  await evaluate(`${rows}[90].scrollIntoView({block:"center"})`)
  const scroll = await evaluate("scrollY")
  await evaluate(`${rows}[90].cells[2].click()`)
  await wait('document.querySelector("dialog[open] h2")?.innerText === "Business Premium 91"')
  await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
  await wait(`document.activeElement === ${rows}[90].querySelector("[aria-haspopup=dialog]")`)
  assert.equal(await evaluate("scrollY"), scroll)
  assert.equal(await evaluate('document.querySelector("thead th").getBoundingClientRect().top'), 0)
  await button("Seats / units")
  await count(50)
  await wait(`${first}.querySelector("small").textContent === "BUSINESS_125"`)
  await evaluate(`${rows}[49].scrollIntoView()`)
  await count(100)
  await evaluate("scrollTo(0,0)")
  await change('input[aria-label="Search subscriptions"]', "Business")
  await count(50)
  await click("details:has(select) summary")
  await change("details select", "30")
  await wait('document.querySelector(".license-exports a").href.includes("renewal=30")')
  // The fictional CSV carries the production export path in its fragment.
  const path = await evaluate('document.querySelector(".license-exports a").hash.slice(1)')
  const { pathname, searchParams: query } = new URL(path, "http://localhost")
  assert.equal(pathname, "/api/v1/admin/licenses/export")
  assert.ok(query.get("customerId"))
  assert.equal(query.get("status"), "active")
  assert.equal(query.get("search"), "Business")
  assert.equal(query.get("renewal"), "30")

  for (const width of [1280, 360, 690]) {
    await resize(width)
    await evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))")
    assert.ok(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), width + "px inventory overflow")
  }
  await button("Columns")
  await change('select[aria-label="Add column"]', "billing")
  await click('[aria-label="Move up Billing"]')
  await button("Apply")
  await wait(`${first}.innerText.includes("monthly")`)
  await visit(page)
  await count(50)
  await wait(`${first}.innerText.includes("monthly")`)
  assert.ok(await evaluate(`${first}.innerText.indexOf("monthly") < ${first}.innerText.indexOf("Request change")`))
  await click("tbody input")
  await button("Seats / units")
  await wait(`${rows}[0].querySelector("small").textContent === "BUSINESS_1"`)
  await button("Show selected")
  await count(1)
  await wait('document.querySelector(".license-exports").textContent.includes("Selection does not change")')
  // The widest a column may grow still leaves every other column in place.
  await resize(1280)
  const headers = 'document.querySelectorAll("thead th").length'
  await wait('[...document.querySelectorAll("thead th")].some(th => th.innerText === "Renewal")')
  const before = await evaluate(headers)
  for (let i = 0; i < 40; i++) await evaluate(`document.querySelector("[role=separator]").dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", bubbles: true }))`)
  assert.equal(await evaluate(headers), before)
  await click(".customer-switcher-trigger")
  await click('.customer-switcher-option[aria-selected="false"]')
  await wait('location.search.includes("customerId=")')
  await count(50)
  assert.equal(await evaluate('document.querySelectorAll("tbody input:checked").length'), 0)
  // Customers use the same table, without an export.
  await visit("customer-licenses?tab=subscriptions&state=inventory")
  await count(50)
  assert.equal(await evaluate('document.querySelectorAll(".license-exports").length'), 0)
  await evaluate(`${first}.cells[2].click()`)
  await wait('document.querySelector("dialog[open] h2")?.innerText === "Business Premium 125"')
  await button("Request change", "dialog[open] ")
  await wait('!document.querySelector("dialog[open]") && document.querySelector("#request-cart").innerText.includes("Business Premium 125")')

  await resize(1280)
  await visit("admin-devices?state=inventory")
  await count(50)
  await wait(`${first}.innerText.includes("DEMO-120")`)
  for (const [last, total] of [[49, 100], [99, 120]]) {
    await evaluate(`${rows}[${last}].scrollIntoView()`)
    await count(total)
  }
  await evaluate("scrollTo(0,0)")
  await click("tbody input")
  await click("details:has(select) summary")
  await change("details select", "preview-office")
  await count(50)
  await wait('document.body.innerText.includes("1 selected (1 outside this view)")')
  await button("Serial")
  await wait(`${first}.innerText.includes("DEMO-001")`)
  await button("Show selected")
  await count(1)
  assert.ok(await evaluate(`${first}.innerText.includes("DEMO-120")`))
  await button("Show all results")
  await count(50)
  // Read the generated blob without saving a browser download.
  await evaluate(`document.addEventListener("click", event => {
    if (!event.target.matches("a[download]")) return
    event.preventDefault()
    window.csv = fetch(event.target.href).then(response => response.text())
  }, true)`)
  await click(".device-exports summary")
  await button("Filtered devices (60)")
  const csv = await evaluate("window.csv")
  assert.deepEqual(csv.split("\n").slice(1).map(line => line.split(",")[0]),
    Array.from({ length: 60 }, (_, i) => '"DEMO-' + String(2 * i + 1).padStart(3, "0") + '"'))
  await click(".device-exports summary")
  await button("Selected devices (1)")
  assert.equal((await evaluate("window.csv")).split("\n")[1].split(",")[0], '"DEMO-120"')
  // The move acts on the selected device, although the filter hides it.
  await button("Move selected")
  await wait('document.querySelector(".autopilot-modal-card")?.innerText.includes("1 selected · Field devices")')
  await button("Cancel")
  await wait('!document.querySelector(".autopilot-modal-card")')
  for (const width of [360, 690]) {
    await resize(width)
    await evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))")
    assert.ok(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), width + "px devices overflow")
    if (width === 360) await wait('!document.querySelector("th [role=separator]")')
  }
  await visit("customer-devices?state=inventory")
  await count(50)
  await evaluate('document.querySelector("tbody button[aria-haspopup=dialog]").focus()')
  await click("tbody button[aria-haspopup=dialog]")
  await wait('document.querySelector("dialog[open] h2")?.innerText === "DEMO-120"')
  await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
  await wait(`!document.querySelector("dialog[open]") && document.activeElement === ${first}.querySelector("[aria-haspopup=dialog]")`)
}
