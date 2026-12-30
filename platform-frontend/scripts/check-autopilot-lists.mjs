import assert from "node:assert/strict"
import { writeFileSync } from "node:fs"
import { join } from "node:path"
import { setTimeout as delay } from "node:timers/promises"

export async function checkAutopilotLists({ evaluate, wait, send, visit, resize, scheme }) {
  const selector = target => `document.querySelector(${JSON.stringify(target)})`
  async function click(target) {
    await wait(selector(target))
    await evaluate(selector(target) + ".click()")
  }
  const button = name => `[...document.querySelectorAll("button")].find(b => b.textContent.trim() === ${JSON.stringify(name)})`
  async function press(name) {
    await wait(button(name) + " && !" + button(name) + ".disabled")
    await evaluate(button(name) + ".click()")
  }
  const change = (target, value) => evaluate(`(() => {
    const field = ${selector(target)}
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field), "value").set.call(field, ${JSON.stringify(value)})
    field.dispatchEvent(new Event(field.tagName === "SELECT" ? "change" : "input", { bubbles: true }))
  })()`)
  const text = value => wait(`document.body.innerText.includes(${JSON.stringify(value)})`)
  async function capture(name) {
    if (!process.env.AUTOPILOT_SCREENSHOTS) return
    for (const theme of ["light", "dark"]) {
      await evaluate(`document.documentElement.dataset.theme = "${theme}"`)
      for (const width of [1440, 690, 390]) {
        await resize(width)
        await delay(200)
        assert.ok(await evaluate('[document.documentElement,...document.querySelectorAll("dialog[open],dialog[open] article,.modal-content")].every(e => e.scrollWidth <= e.clientWidth + 1)'), name + " overflow at " + width)
        const { data } = await send("Page.captureScreenshot")
        writeFileSync(join(process.env.AUTOPILOT_SCREENSHOTS, name + "-" + theme + "-" + width + ".png"), Buffer.from(data, "base64"))
      }
    }
    await resize(1440)
  }
  const first = "tbody tr:first-child input"
  const header = "thead input"
  const drawer = "dialog[open]"
  const close = async () => {
    await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
    await wait("!" + selector(drawer))
  }
  await resize(1440)
  await visit("admin-devices?state=inventory")
  await wait(selector(first))
  await capture("devices")
  await click(first)
  await wait(selector(header) + ".indeterminate")
  for (const os of ["light", "dark"]) {
    await scheme(os)
    for (const theme of ["light", "dark"]) {
      await evaluate(`document.documentElement.dataset.theme = "${theme}"`)
      const actual = await evaluate(`(() => {
        const [partial, checked, empty] = document.querySelectorAll("table input[type=checkbox]")
        const style = (node, pseudo) => getComputedStyle(node, pseudo)
        return [style(empty).backgroundColor, style(empty).borderTopColor, style(checked).backgroundColor,
          style(partial).backgroundColor, style(checked, "::before").borderRightColor,
          style(partial, "::before").backgroundColor, style(empty).appearance]
      })()`)
      assert.deepEqual(actual, [theme === "light" ? "rgb(255, 255, 255)" : "rgb(18, 22, 27)",
        theme === "light" ? "rgb(123, 135, 147)" : "rgb(98, 110, 124)", "rgb(0, 120, 212)", "rgb(0, 120, 212)",
        "rgb(255, 255, 255)", "rgb(255, 255, 255)", "none"])
    }
  }
  await send("Emulation.setEmulatedMedia", { features: [{ name: "forced-colors", value: "active" }] })
  assert.equal(await evaluate(`getComputedStyle(${selector(first)}).appearance`), "auto")
  await scheme("light")
  await capture("selection")
  await press("Remove selected")
  await text("Remove selected devices")
  await press("Cancel")
  await click("tbody tr:nth-child(3) input")
  await click('tbody [aria-haspopup="dialog"]')
  await wait(selector("dialog[open] h2"))
  await capture("device-detail")
  await press("Move device")
  await wait(selector(".modal-card select"))
  await text("1 selected ·")
  await press("Cancel")
  await wait('document.querySelectorAll("tbody input:checked").length === 2')
  await press("Move selected")
  await wait(selector(".modal-card select"))
  await change(".modal-card select", "//new")
  await wait(selector(".modal-card input"))
  await change(".modal-card input", "Uncertain move")
  await press("Review move")
  await click(".modal-card input[type=checkbox]")
  await press("Move devices")
  await text("Check Operations and Partner Center")
  assert.ok(await evaluate(button("Move devices") + ".disabled"))
  assert.ok(await evaluate(button("Change target") + ".disabled"))
  await capture("move-unknown")
  await press("Cancel")
  await wait(button("Move selected") + ".disabled")
  for (const count of [1, 2]) for (const create of [false, true]) {
    await visit((count === 1 ? "customer" : "admin") + "-devices?state=inventory")
    await click(first)
    if (count === 2) await click("tbody tr:nth-child(3) input")
    await press("Move selected")
    await wait(selector(".modal-card select"))
    assert.deepEqual(await evaluate('[...document.querySelector(".modal-card select").options].map(option => option.value)'), ["", "preview-office", "//new"])
    await change(".modal-card select", create ? "//new" : "preview-office")
    if (create) {
      await wait(selector(".modal-card input"))
      await change(".modal-card input", "OFFICE LAPTOPS")
      await text("already exists")
      assert.ok(await evaluate(button("Review move") + ".disabled"))
      await change(".modal-card input", "Workshop laptops")
      if (count === 2) await capture("move-new")
    }
    await press("Review move")
    await text("Confirm device move")
    await text(create ? "Workshop laptops" : "Office laptops")
    await text("Registration is not proven for " + count + " of " + count)
    assert.ok(await evaluate(button("Move devices") + ".disabled"))
    if (count === 2 && !create) await capture("move-review")
    await click(".modal-card input[type=checkbox]")
    await press("Move devices")
    await wait(selector("dialog[open] article"))
    await text("preview-move")
    await close()
  }
  await visit("admin-devices?tab=operations")
  await wait(selector('table[aria-label="Device operations"]'))
  await text("16 / 24")
  await text("Awaiting result")
  await capture("operations")
  await click("details:has(select) summary")
  await change("details select", "move")
  await wait('document.querySelectorAll("tbody tr").length === 2')
  await press("Clear filters")
  await change('input[aria-label="Search operations"]', "preview-failed")
  await wait('document.querySelectorAll("tbody tr").length === 1')
  await click('tbody [aria-haspopup="dialog"]')
  await text("2 registered · 1 failed · 1 unconfirmed")
  await text("Check Partner Center")
  await text("Check stopped · results unconfirmed")
  await text("Row 1 · Field devices")
  assert.ok(await evaluate('!document.querySelector("dialog[open] progress")'))
  await capture("operation-detail")
  for (const os of ["light", "dark"]) {
    await scheme(os)
    for (const theme of ["light", "dark"]) {
      await evaluate(`document.documentElement.dataset.theme = "${theme}"`)
      const field = selector("dialog[open] input")
      const background = () => evaluate(`getComputedStyle(${field}).backgroundColor`)
      assert.equal(await background(), theme === "light" ? "rgb(255, 255, 255)" : "rgb(18, 22, 27)")
      await click("dialog[open] input")
      await wait('!document.querySelector("dialog[open]").innerText.includes("PREVIEW-001")')
      assert.equal(await background(), "rgb(0, 120, 212)")
      await text("PREVIEW-004")
      await text("PREVIEW-003")
      await click("dialog[open] input")
      await text("PREVIEW-001")
    }
  }
  await scheme("light")
  await close()
  await visit("customer-devices?tab=operations&operationId=preview-active")
  await wait(selector("dialog[open] article"))
  await text("Check progress")
  await text("16 registered")
  await close()
  await visit("customer-devices?tab=operations&operationId=preview-missing")
  await text("This operation is not available for this customer.")
  await capture("missing-operation")
  await visit("customer-devices?role=viewer&tab=operations")
  await wait(selector("tbody tr"))
  assert.ok(await evaluate('!document.querySelector("#autopilot-tab-operations, tbody input")'))
}
