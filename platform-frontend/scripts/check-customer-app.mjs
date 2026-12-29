import assert from "node:assert/strict"

export async function checkCustomerApp({ visit, resize, scheme, evaluate, wait, send }) {
  const button = label => `[...document.querySelectorAll("button")].find(b => b.innerText === "${label}")`
  const key = async (key, windowsVirtualKeyCode) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, windowsVirtualKeyCode, text: key === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  const setup = button("Set up customer app")
  const submit = button("Check and save")
  const open = async () => {
    await wait(setup)
    await evaluate(setup + ".focus()")
    await key("Enter", 13)
    await wait('document.querySelector(".modal-close") === document.activeElement')
    await key("Tab", 9)
    await wait('document.activeElement.innerText === "Open the full guide"')
    assert.ok(await evaluate('document.activeElement.href.endsWith("/docs/APP-REGISTRATION.md#part-3-customer-portal-app-optional")'))
    assert.deepEqual(await evaluate('[...document.querySelectorAll(".modal-content button")].map(b => b.getAttribute("aria-label"))'),
      ["console", "access", "customers"].map(name => "Copy https://" + name + ".example.test/api/customer-auth/callback/customer"))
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
      await open()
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
  await wait('document.body.innerText.includes("encrypted customer app cannot be read")')
  assert.equal(await evaluate("Boolean(" + setup + ")"), false)
  // Without a working app, an enabled customer can still be turned off, and none can be turned on.
  assert.deepEqual(await evaluate('[...document.querySelectorAll("tbody input[role=switch]")].map(e => [e.checked, e.disabled])'), [[true, false], [false, true]])
}
