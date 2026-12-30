import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

export async function checkAccounting({ visit, resize, evaluate, wait, send, scheme }) {
  const has = value => `document.body.innerText.includes(${JSON.stringify(value)})`
  const key = async (key, windowsVirtualKeyCode) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, windowsVirtualKeyCode, text: key === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  const button = label => `[...document.querySelectorAll("button")].find(b => b.innerText === "${label}")`
  const click = async label => {
    await wait(button(label) + " && !" + button(label) + ".disabled")
    await evaluate(button(label) + ".click()")
  }
  const type = async (selector, value) => {
    await evaluate(`document.querySelector("${selector}").focus()`)
    await send("Input.insertText", { text: value })
  }
  const fits = async () => {
    for (const width of [390, 690, 1440]) {
      await resize(width)
      for (const theme of ["light", "dark"]) {
        await scheme(theme)
        await evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(true))))")
        assert.ok(await evaluate("document.documentElement.scrollWidth <= innerWidth && [...document.querySelectorAll('dialog[open] article')].every(e => e.scrollWidth <= e.clientWidth)"), width + " " + theme)
      }
    }
    await scheme("light")
    await resize(390)
  }
  await visit("accounting")
  await wait(has("Not linked"))
  await fits()
  await click("Check connection")
  await wait(has("Connection checked"))
  await type("#accounting-token", "synthetic-token")
  await click("Save settings")
  await wait(has("Accounting settings saved"))
  assert.equal(await evaluate('document.querySelector("#accounting-token").value'), "")
  await evaluate('[...document.querySelectorAll("tbody tr")].find(r => r.innerText.includes("Not linked")).querySelector("[aria-haspopup=dialog]").focus()')
  await key("Enter", 13)
  await wait('document.querySelector("dialog[open] input[name=number]")')
  await type("input[name=number]", "0084")
  await click("Link number")
  await wait(has("Customer number linked"))
  await fits()
  await click("Unlink number")
  await click("Confirm unlink")
  await wait(has("Customer number unlinked"))
  await key("Escape", 27)
  await wait('!document.querySelector("dialog[open]")')
  await click("Remove token")
  await click("Confirm removal")
  await wait(has("Token removed"))
  await visit("accounting?state=unreadable")
  await wait(has("token cannot be read"))
  for (const area of ["customer", "admin"]) {
    await visit(area + "-billing?tab=customer-invoices&customerId=cust-1")
    await wait(has("INV-120"))
    for (const word of ["Payments on account", "Part paid", "Disputed", "01.12.2026", "15.12.2026", "35,25 EUR", "-12,50 USD", "Cancelled", "Credit note", "Download PDF"])
      assert.ok(await evaluate(has(word)), word)
    assert.equal(await evaluate(has("Microsoft invoices")), area === "admin")
    await fits()
    await evaluate('document.querySelector("tbody button[aria-haspopup=dialog]").focus()')
    await key("Enter", 13)
    await wait('document.querySelector("dialog[open]")?.innerText.includes("Download PDF")')
    await fits()
    await key("Escape", 27)
    await wait('!document.querySelector("dialog[open]")')
  }
  for (const [state, label] of [["disabled", "turned off"], ["unlinked", "No accounting number"], ["unreadable", "cannot be read"], ["empty", "No invoices"]]) {
    await visit("customer-billing?tab=customer-invoices&state=" + state)
    await wait(has(label))
    if (state !== "empty") assert.equal(await evaluate(has("0,00 EUR")), false)
  }
  await visit("customer-billing?tab=customer-invoices&state=module-off")
  assert.equal(await evaluate('document.querySelector("a[href*=customer-invoices]")'), null)
  await resize(1440)
  console.log("Checked accounting settings and customer invoices")
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkAccounting(await open()) })
}
