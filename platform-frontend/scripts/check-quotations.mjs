import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

export async function checkQuotations({ visit, resize, evaluate, wait, send, scheme }) {
  const key = async (key, windowsVirtualKeyCode) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, windowsVirtualKeyCode, text: key === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  const button = text => `[...document.querySelectorAll("button")].find(b => b.innerText === ${JSON.stringify(text)})`
  const click = async label => {
    await wait(button(label) + " && !" + button(label) + ".disabled")
    await evaluate(button(label) + ".click()")
  }
  const first = 'document.querySelector("tbody button[aria-haspopup=dialog]")'
  const open = async () => {
    await wait(first)
    await evaluate(first + ".focus()")
    await key("Enter", 13)
    await wait('document.querySelector("dialog[open] article")')
  }
  const fits = async () => {
    for (const width of [390, 690, 1440]) {
      await resize(width)
      for (const theme of ["light", "dark"]) {
        await scheme(theme)
        await evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(true))))")
        assert.ok(await evaluate("document.documentElement.scrollWidth <= innerWidth && [...document.querySelectorAll('dialog[open] article, .modal-card, .modal-footer')].every(e => e.scrollWidth <= e.clientWidth)"), width + " " + theme)
      }
    }
    await scheme("light")
  }
  await visit("admin-billing?tab=quotations")
  await wait(first)
  await fits()
  await open()
  await wait(button("Send quotation"))
  await fits()
  await key("Escape", 27)
  await wait("document.activeElement === " + first)
  await open()
  await click("Edit draft")
  await wait(button("Save draft"))
  await fits()
  await key("Escape", 27)
  await wait('!document.querySelector(".modal-card")')
  await open()
  await click("Send quotation")
  await click("Confirm send quotation")
  await wait('document.body.innerText.includes("Quotation sent to the portal.")')
  await evaluate('document.querySelector(".billing-page input[type=search]").focus()')
  await send("Input.insertText", { text: "Q-000126" })
  await wait('document.querySelectorAll("tbody tr").length === 1')
  await open()
  await click("Create requests")
  await click("Confirm create requests")
  await wait('document.body.innerText.includes("Local requests created.")')
  await click("Clear filters")
  await wait('document.querySelectorAll("tbody tr").length === 8')
  await evaluate('document.querySelector(".billing-page details summary").click()')
  await evaluate(`(() => {
    const select = document.querySelector(".billing-page details select")
    select.value = "created"
    select.dispatchEvent(new Event("change", { bubbles: true }))
  })()`)
  await wait('document.querySelectorAll("tbody tr").length === 2')
  // A draft from before a currency change can still be edited and says what saving does.
  await visit("admin-billing?tab=quotations&state=repriced")
  await open()
  await click("Edit draft")
  await wait('document.body.innerText.includes("The billing currency is now EUR.")')
  await wait(button("Save draft") + " && !" + button("Save draft") + ".disabled")
  await fits()
  await key("Escape", 27)
  await visit("customer-quotations")
  await wait(first)
  assert.ok(!await evaluate('document.body.innerText.includes("Draft")'))
  await fits()
  await open()
  await fits()
  await click("Accept quotation")
  await wait('document.body.innerText.includes("Quotation accepted.")')
  await open()
  await click("Decline quotation")
  await wait('document.body.innerText.includes("Quotation declined.")')
  await visit("customer-quotations?role=viewer")
  await open()
  assert.equal(await evaluate("Boolean(" + button("Accept quotation") + " || " + button("Decline quotation") + ")"), false)
  await key("Escape", 27)
  await visit("admin-billing")
  await click("Create estimate")
  await wait(button("Save as quotation"))
  await wait('document.querySelector(".estimate-fields select")?.options.length > 1')
  await evaluate(`(() => {
    const select = document.querySelector(".estimate-fields select")
    select.value = "0"
    select.dispatchEvent(new Event("change", { bubbles: true }))
  })()`)
  await click("Add product")
  await fits()
  await click("Save as quotation")
  await wait('document.body.innerText.includes("Saving quotations is off in preview.")')
  await click("Download PDF")
  await wait('document.body.innerText.includes("PDF downloads are unavailable in preview.")')
  await key("Escape", 27)
}

if (process.argv[1] === fileURLToPath(import.meta.url)) await withPreview(async tab => checkQuotations(await tab()))
