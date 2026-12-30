import assert from "node:assert/strict"

export async function checkCustomerApp({ visit, resize, scheme, evaluate, wait, send }) {
  const button = label => `[...document.querySelectorAll("button")].find(b => b.innerText === "${label}")`
  const key = async (key, windowsVirtualKeyCode, modifiers = 0) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, windowsVirtualKeyCode, modifiers, text: key === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  const setup = button("Set up customer app")
  const submit = button("Check and save")
  const open = async (copy = false) => {
    await wait(setup)
    await evaluate(setup + ".focus()")
    await key("Enter", 13)
    await wait('document.querySelector(".modal-content .field-label input") === document.activeElement')
    await key("Tab", 9, 8)
    await key("Tab", 9, 8)
    await wait('document.activeElement.innerText === "Open the full guide"')
    assert.ok(await evaluate('document.activeElement.href.endsWith("/docs/APP-CUSTOMER-PORTAL.md")'))
    assert.match(await evaluate('document.querySelector(".modal-content").innerText'), /existing or shared app would drop its other settings/)
    assert.deepEqual(await evaluate('[...document.querySelectorAll(".modal-content details button")].map(b => b.getAttribute("aria-label"))'),
      ["console", "access", "customers"].map(name => "Copy https://" + name + ".example.test/api/customer-auth/callback/customer"))
    if (copy) {
      await evaluate('Object.defineProperty(navigator, "clipboard", {configurable: true, value: undefined})')
      await evaluate('document.querySelector(".modal-content .field-label input").focus()')
      await send("Input.insertText", { text: fields[0] })
      await evaluate(button("Copy manifest 1") + ".focus()")
      await key("Enter", 13)
      await wait('document.querySelector(".modal-content textarea[readonly]")')
      const first = await evaluate('JSON.parse(document.querySelector(".modal-content textarea").value)')
      assert.equal(first.appId, fields[0])
      assert.equal(first.api.requestedAccessTokenVersion, 2)
      await evaluate('delete navigator.clipboard')
    }
    await fits()
    await evaluate(button("Enter app details") + ".click()")
    await wait('document.activeElement.id === "customer-client-id"')
    assert.equal(await evaluate('document.querySelector("#customer-expiry").placeholder'), "DD.MM.YYYY")
    assert.ok(await evaluate('document.querySelector("#customer-expiry + p").innerText.includes("DD.MM.YYYY")'))
  }
  const fits = async () => assert.ok(await evaluate(`document.documentElement.scrollWidth <= document.documentElement.clientWidth &&
    [...document.querySelectorAll(".modal-content,.modal-footer,.modal-card")].every(e => e.scrollWidth <= e.clientWidth + 1)`))
  const fields = ["00000000-0000-0000-0000-000000000005", "synthetic-preview", "01.01.2034"]
  const values = '[...document.querySelectorAll("#customer-app input")].map(e => e.value)'
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [1440, 690, 390]) {
      await resize(width, 800)
      await visit("customer-sign-in?mode=validation-error")
      await wait(setup)
      await evaluate(`document.querySelector('.appearance-option input[value="${theme}"]').click()`)
      await wait(`document.documentElement.dataset.theme === "${theme}"`)
      assert.ok(await evaluate('[...document.querySelectorAll("tbody input[role=switch]")].every(e => e.disabled)'))
      await open(true)
      assert.deepEqual(await evaluate(values), [fields[0], "", ""])
      await evaluate(`document.querySelectorAll("#customer-app input").forEach((e,i) => { e.value = ${JSON.stringify(fields)}[i] })`)
      await evaluate(submit + ".click()")
      await wait('document.querySelector("#customer-app [role=alert]")')
      assert.deepEqual(await evaluate(values), fields)
      await fits()
      await key("Escape", 27)
      await wait("document.activeElement === " + setup)
      await open()
      assert.deepEqual(await evaluate(values), ["", "", ""])
      await evaluate(`document.querySelectorAll("#customer-app input").forEach((e,i) => { e.value = ${JSON.stringify(fields)}[i] })`)
      await evaluate(submit + ".click()")
      await wait(button("Manage app"))
      await wait('document.querySelector("tbody input[role=switch]:enabled")')
      await fits()
      await evaluate(button("Manage app") + ".click()")
      await wait('document.activeElement.id === "customer-client-id"')
      assert.deepEqual(await evaluate(values), [fields[0], "", ""])
      await key("Escape", 27)
    }
  }
  await visit("customer-sign-in?mode=unreadable")
  await wait('document.body.innerText.includes("STYRIMP - Customer Portal settings cannot be read")')
  assert.equal(await evaluate("Boolean(" + setup + ")"), false)
  // Without a working app, an enabled customer can still be turned off, and none can be turned on.
  assert.deepEqual(await evaluate('[...document.querySelectorAll("tbody input[role=switch]")].map(e => [e.checked, e.disabled])'), [[true, false], [false, true]])
}
