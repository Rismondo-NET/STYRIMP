import assert from "node:assert/strict"

export async function checkConnections({ visit, resize, evaluate, wait }) {
  const calls = 'performance.getEntriesByType("mark").map(m => m.name).filter(name => name.startsWith("/api/v1/admin/flytimp"))'
  const rows = 'document.querySelectorAll("tbody tr").length'
  const drawer = 'document.querySelector("dialog[open] article")'
  const click = text => evaluate(`[...document.querySelectorAll("button")].find(b => b.innerText.startsWith("${text}")).click()`)
  for (const width of [1440, 390]) {
    await resize(width)
    await visit("flytimp?state=inventory")
    await wait(rows + " === 50")
    await evaluate("scrollTo(0, document.body.scrollHeight)")
    await wait(rows + " === 100")
    await evaluate('scrollTo(0, 0); document.querySelector("thead th button").click()')
    await wait(rows + ' === 50 && document.querySelector("tbody").innerText.includes("Company 124")')
    await click("Not set up")
    await wait('document.body.innerText.includes("50 of 126 customers loaded")')
    await evaluate(`(() => {
      const field = document.querySelector('input[type=search]')
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, "tenant-124")
      field.dispatchEvent(new Event("input", { bubbles: true }))
    })()`)
    await wait(rows + " === 1")
    const requests = (await evaluate(calls)).map(path => new URL(path, "http://preview.invalid"))
    assert.equal(requests.length, 5)
    assert.ok(requests.every(url => url.pathname.endsWith("/page")))
    assert.equal(requests[1].searchParams.get("cursor"), "50")
    assert.equal(requests[2].searchParams.get("direction"), "desc")
    assert.equal(requests[3].searchParams.get("view"), "not_configured")
    assert.equal(requests[4].searchParams.get("search"), "tenant-124")
    await visit("flytimp?state=inventory&customerId=connection-124&setup=1")
    await wait(drawer + '?.querySelector("[name=credential]")')
    assert.ok(await evaluate('!document.querySelector("tbody").innerText.includes("Company 124")'))
    assert.equal((await evaluate(calls)).length, 1)
    await evaluate('document.querySelector("dialog[open] header button").click()')
    await click("Unavailable")
    await wait(rows + " === 1")
    await evaluate('document.querySelector("tbody button[aria-haspopup=dialog]").click()')
    await wait(drawer + '?.innerText.includes("Check now")')
    await click("Check now")
    await wait(drawer + '?.innerText.includes("Connection checked.") && ' + drawer + '?.innerText.includes("Connected") && ' + rows + " === 0")
    await click("Unlink FLYTIMP")
    await click("Confirm unlink")
    await wait(drawer + '?.innerText.includes("Revoke the credential") && ' + drawer + '?.querySelector("[name=credential]")')
    await evaluate(`(() => {
      const field = document.querySelector('dialog[open] [name=credential]')
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, "synthetic")
      field.dispatchEvent(new Event("input", { bubbles: true }))
    })()`)
    await click("Test connection")
    await wait(drawer + '?.innerText.includes("Save connection")')
    await click("Save connection")
    await wait(drawer + '?.innerText.includes("Connection checked.") && ' + drawer + '?.innerText.includes("Replace credential")')
  }
}
