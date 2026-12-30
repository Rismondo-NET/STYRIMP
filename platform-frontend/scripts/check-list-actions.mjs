import assert from "node:assert/strict"

// The preview uses both Response.json and new Response for a failed read.
// Turn the second retry into a successful empty page, using only local data.
export async function checkListActions({ visit, resize, evaluate, wait, send }) {
  const enter = async () => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key: "Enter", windowsVirtualKeyCode: 13, text: type === "keyDown" ? "\r" : "" })
  }
  await resize(1440)
  for (const page of ["customers", "admin-orders", "admin-change-requests"]) {
    await visit(page + "?state=error")
    const retry = 'document.querySelector("main [role=alert] button")'
    await wait(retry)
    await evaluate(`window.firstRetry = ${retry}; firstRetry.focus()`)
    await enter()
    await wait(`${retry} && ${retry} !== firstRetry && document.activeElement === ${retry}`)
    await evaluate(`(() => {
      const original = window.Response
      const empty = () => original.json({ items: [], customerCount: 0, counts: { all: 0 }, total: 0, nextCursor: null })
      window.Response = class extends original {
        constructor(body, options) {
          if (options?.status === 503) return empty()
          super(body, options)
        }
        static json(data, options) { return options?.status === 503 ? empty() : original.json(data, options) }
      }
    })()`)
    await enter()
    await wait('document.querySelector("main .empty-panel")')
    assert.ok(await evaluate('document.activeElement.matches("main h1, main input[type=search]")'), page + " lost retry focus")
  }

  for (const [page, actions] of [
    ["admin-orders?state=inventory", ["Approve", "Reject..."]],
    ["customer-orders?state=inventory", ["Withdraw..."]],
    ["admin-change-requests?state=many", ["Approve", "Reject..."]],
    ["admin-licenses?tab=subscriptions&state=inventory", ["Request change"]],
    ["customer-licenses", ["Add to request", "Decrease quantity", "Increase quantity"]],
  ]) {
    await visit(page)
    await wait('document.querySelector("tbody .ui-button")')
    for (const action of actions) {
      const names = await evaluate(`[...document.querySelectorAll("tbody button")].filter(button =>
        button.innerText === "${action}" || button.ariaLabel?.startsWith("${action} ")).map(button => button.ariaLabel)`)
      assert.ok(names.length > 1 && names.every(name => name?.startsWith(action + " ")), page + " " + action)
      assert.equal(new Set(names).size, names.length, "Repeated name for " + action)
    }
  }

  for (const width of [390, 690, 1024, 1280, 1440]) {
    await resize(width)
    await visit("customer-licenses")
    const jump = 'document.querySelector(".cart-jump")'
    await wait('document.querySelector(".license-catalog-table tbody tr[aria-hidden]")')
    assert.ok(await evaluate(`${jump}.compareDocumentPosition(document.querySelector("table")) & Node.DOCUMENT_POSITION_FOLLOWING`))
    assert.ok(await evaluate("document.documentElement.scrollWidth <= innerWidth"), "Cart link overflow at " + width)
    if (width === 1440) assert.notEqual(await evaluate(`getComputedStyle(${jump}).clipPath`), "none")
    await evaluate(jump + ".focus()")
    assert.equal(await evaluate(`getComputedStyle(${jump}).clipPath`), "none")
    await enter()
    await wait('document.activeElement.id === "request-cart"')
    await evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(true))))")
    assert.ok(await evaluate('document.querySelector("#license-cart-title").getBoundingClientRect().bottom <= innerHeight'), width + "px cart scrolled out of view")
    if (width === 1280) {
      // The page sees scrolls within a few frames as one. A person leaves and returns more slowly.
      const pause = () => evaluate("new Promise(done => setTimeout(() => done(true), 300))")
      await pause()
      await evaluate("scrollBy(0, -1500)")
      await pause()
      await evaluate("scrollBy(0, 1450)")
      await wait('document.body.innerText.includes("55 of 55 licenses")')
      assert.equal(await evaluate("document.activeElement.id"), "request-cart", "Loading must not need focus to leave the cart")
    }
    if (width < 1400) {
      await wait('document.querySelector("tbody tr:last-child input")')
      await evaluate('document.querySelector("tbody tr:last-child input").focus()')
      await wait('document.body.innerText.includes("55 of 55 licenses")')
    }
  }

  await resize(1280)
  await visit("admin-billing")
  await wait('document.querySelector(".table-wrap[data-fits] .billing-estimate")')
  assert.equal(await evaluate('document.querySelector(".billing-estimate thead tr").offsetHeight'), 48)
  const targets = async (page, selector, min) => {
    await visit(page)
    await wait(`document.querySelector('${selector}')`)
    assert.ok(await evaluate(`[...document.querySelectorAll('${selector}')].every(e => Math.min(e.offsetHeight, e.offsetWidth) >= ${min})`), page + " small target")
  }
  await resize(1440)
  await targets("admin-overview", ".overview-standing a", 24)
  await targets("platform-updates", ".customers-switch", 24)
  await targets("access-recovery", "main details summary", 24)
  await send("Emulation.setTouchEmulationEnabled", { enabled: true })
  try {
    await targets("admin-billing?tab=azure", "main details:has(table) summary", 44)
    await targets("client-secrets?state=configured", ".client-secrets-id button", 44)
  } finally {
    await send("Emulation.setTouchEmulationEnabled", { enabled: false })
  }
}
