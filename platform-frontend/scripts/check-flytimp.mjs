import assert from "node:assert/strict"

export async function checkFlytimp({ visit, resize, evaluate, wait }) {
  const toggle = 'document.querySelector(\'[aria-label="Software deployment access"][role=switch]\')'
  const drawer = 'document.querySelector("dialog[open] article")'
  const submit = drawer + '.querySelector("button[type=submit]")'
  const fill = (name, value) => evaluate(`(() => {
    const field = ${drawer}.querySelector('[name="${name}"]')
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, "${value}")
    field.dispatchEvent(new Event("input", { bubbles: true }))
  })()`)
  const test = async () => {
    await wait(submit + '?.innerText === "Test connection"')
    await evaluate(submit + ".click()")
    await wait(submit + '?.innerText === "Save connection"')
    assert.ok(await evaluate(drawer + '.innerText.includes("00000000-0000-0000-0000-000000000010")'))
  }
  for (const width of [360, 690]) {
    await resize(width)
    await visit("customer?customerId=cust-switcher-0")
    await wait(toggle + "?.disabled")
    for (const fact of ["Connection · Not set up", "Saved report · No saved report", "Customer portal · Hidden"]) {
      assert.ok(await evaluate(`document.querySelector("#software").innerText.includes("${fact}")`))
    }
    const href = await evaluate('document.querySelector("#portal-access a[href*=flytimp]").getAttribute("href")')
    assert.equal(href, "/preview/flytimp?customerId=cust-switcher-0&setup=1")
    await visit(href.slice("/preview/".length))
    await wait(drawer + '?.querySelector("[name=credential]")')
    assert.equal(await evaluate(drawer + '.querySelector("[name=address]").value'), "https://software.example.test")
    await fill("credential", "synthetic")
    await test()
    await fill("address", "https://new.example.test")
    await test()
    await fill("credential", "replacement")
    await test()
    assert.ok(await evaluate(`${drawer}.scrollWidth <= ${drawer}.clientWidth && document.documentElement.scrollWidth <= innerWidth`))
    await evaluate(submit + ".click()")
    await wait(drawer + '?.innerText.includes("Replace credential")')
    assert.equal(await evaluate(drawer + '.querySelector("input[type=password]")'), null)
    await evaluate(drawer + '.querySelectorAll("button")[1].click()')
    await wait(drawer + '?.querySelector("[name=credential]")')
    assert.equal(await evaluate(drawer + '.querySelector("[name=credential]").value'), "")
    await fill("credential", "unsaved")
    await evaluate('document.querySelector("dialog[open] header button").click()')
    await wait('!document.querySelector("dialog[open] article")')
    await evaluate('[...document.querySelectorAll("tbody tr")].find(row => row.innerText.includes("Alpine Services")).querySelector("[aria-haspopup=dialog]").click()')
    await wait(drawer + '?.innerText.includes("Replace credential")')
    await evaluate(drawer + '.querySelectorAll("button")[1].click()')
    await wait(drawer + '?.querySelector("[name=credential]")')
    assert.equal(await evaluate(drawer + '.querySelector("[name=credential]").value'), "")
    await visit("flytimp?customerId=cust-preview-2&setup=1")
    await wait(drawer + '?.innerText.includes("Unlink FLYTIMP")')
    assert.equal(await evaluate(drawer + '.innerText.includes("Replace credential")'), false)
    await visit("customer?customerId=cust-switcher-1")
    await wait(toggle + "?.checked")
    for (const fact of ["Connection · Needs attention", "ago", "Customer portal · Visible"]) {
      assert.ok(await evaluate(`document.querySelector("#software").innerText.includes("${fact}")`))
    }
    await evaluate(toggle + ".click()")
    await wait(toggle + "?.disabled && !" + toggle + ".checked")
    assert.ok(await evaluate('document.querySelector("#software").innerText.includes("Customer portal · Hidden")'))
    assert.ok(await evaluate('!!document.querySelector("#software a[href*=flytimp]")'))
    assert.ok(await evaluate("document.documentElement.scrollWidth <= innerWidth"))
  }
}
