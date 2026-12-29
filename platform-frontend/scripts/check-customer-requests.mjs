import assert from "node:assert/strict"

// The preview sender records each call before it serves the synthetic page.
export async function checkCustomerRequests({ visit, resize, evaluate, wait }) {
  const calls = 'performance.getEntriesByType("mark").map(r => r.name).filter(name => name.includes("/actions/page?"))'
  for (const width of [1440, 390]) for (const audience of ["admin", "customer"]) {
    await resize(width)
    await visit(audience + "-orders?customerId=cust-1&state=inventory")
    await wait('document.body.innerText.includes("50 of 1000 requests loaded")')
    assert.equal(await evaluate(calls + ".length"), 1)
    await evaluate("scrollTo(0, document.body.scrollHeight)")
    await wait('document.body.innerText.includes("100 of 1000 requests loaded")')
    await evaluate('scrollTo(0,0)')
    await wait('document.querySelector("thead button")')
    await evaluate('document.querySelector("thead button").click()')
    await wait('document.body.innerText.includes("50 of 1000 requests loaded")')
    await evaluate('[...document.querySelectorAll(\'[aria-label="Request status"] button\')].find(b => b.textContent.startsWith("All")).click()')
    await wait(calls + '.some(path => path.includes("status=all"))')
    await evaluate(`(() => {
      const field = document.querySelector('#requests input[aria-label="Search requests"]')
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, "Subscription 1000")
      field.dispatchEvent(new Event("input", { bubbles: true }))
    })()`)
    await wait('document.body.innerText.includes("1 of 1 requests loaded")')
    const paths = await evaluate(calls)
    assert.equal(paths.length, 5)
    assert.ok(paths.every(path => path.startsWith("/api/v1/" + (audience === "admin" ? "admin/" : "") + "customers/cust-1/licenses/actions/page?")))
    assert.ok(paths[1].includes("cursor="))
    assert.ok(paths[2].includes("sort=request&direction=asc"))
    assert.ok(paths[4].includes("search=Subscription+1000"))
    assert.equal(await evaluate('document.body.innerText.includes("Export all matching")'), audience === "admin")
  }
  await resize(1280)
  await visit("customer-orders?licenses=disabled&requestId=action-3")
  await wait('document.querySelector("dialog[open]")?.innerText.includes("Data Lab Sandbox")')
  assert.ok(await evaluate(calls + '[0].includes("/azure/actions/page?")'))
  const click = async label => {
    const button = `[...document.querySelectorAll("dialog[open] button")].find(b => b.innerText === "${label}")`
    await wait(button)
    await evaluate(button + ".click()")
  }
  await click("Withdraw...")
  await click("Withdraw request")
  await wait('document.body.innerText.includes("Request withdrawn.")')
  assert.equal(await evaluate(calls + ".length"), 2)
  await visit("customer-azure")
  await wait(calls + '.some(path => path.includes("/azure/actions/page?status=all"))')
  assert.equal(await evaluate(calls + ".length"), 1)
}
