import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

// Runs in a tab of the console check. Run on its own: node scripts/check-partner-invoices.mjs
export async function checkPartnerInvoices({ visit, resize, evaluate, wait, send, scheme }) {
  await send("Emulation.setScrollbarsHidden", { hidden: true })
  const key = async (key, windowsVirtualKeyCode) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, windowsVirtualKeyCode, text: key === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  const text = value => `document.body.innerText.includes(${JSON.stringify(value)})`
  const fits = async label => {
    for (const width of [390, 690, 1440]) {
      await resize(width)
      for (const theme of ["light", "dark"]) {
        await scheme(theme)
        await evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(true))))")
        assert.equal(await evaluate("document.documentElement.scrollWidth <= innerWidth"), true, label + " " + width + " " + theme)
      }
    }
    await scheme("light")
    await resize(1440, 900)
  }
  const base = "admin-billing?tab=invoices"

  // First run and setup: what to do next, no list, nothing to start before the import is on.
  await visit(base + "&state=off")
  await wait(text("No Microsoft invoices yet"))
  assert.ok(await evaluate(text("This is what Microsoft charges you") + " && " + text("It is not an invoice to a customer")))
  assert.ok(await evaluate(text("PartnerBilling.Read.All") + " && " + text("STYRIMP - Partner Center")))
  assert.equal(await evaluate('[...document.querySelectorAll("button")].filter(b => ["Check now", "Import one invoice"].includes(b.innerText)).every(b => b.disabled)'), true)
  assert.equal(await evaluate('document.querySelector("[role=switch]").checked'), false)
  assert.equal(await evaluate('document.querySelector("a[href*=PARTNER-INVOICES]")?.target'), "_blank")
  await fits("setup")
  await visit(base + "&state=first")
  await wait(text("The first import is under way"))
  await visit(base + "&state=permission")
  await wait(text("Check the integration app and billing permission"))
  assert.equal(await evaluate('document.querySelector(".notice-banner-warning").getAttribute("role")'), "alert")
  await fits("failed")

  // The list: a state and a result for each invoice, two currencies never added up.
  await visit(base)
  await wait('document.querySelector("tbody button[aria-haspopup=dialog]")')
  assert.ok(await evaluate(text("Checked against Microsoft's list") + " && " + text("Not verified")))
  assert.equal(await evaluate('[...document.querySelectorAll("table th")].some(th => th.innerText === "Amount" && th.querySelector("button"))'), false)
  await evaluate('document.head.appendChild(document.createElement("style")).textContent = "nextjs-portal { display: none } * { transition: none !important }"')
  await fits("list")
  await evaluate('document.querySelector("tbody button[aria-haspopup=dialog]").focus()')
  await key("Enter", 13)
  await wait('document.querySelector("dialog[open]")')
  await wait('document.querySelector("dialog[open]").innerText.includes("Cannot be checked")')
  const footer = await evaluate('[...document.querySelectorAll("dialog[open] footer a, dialog[open] footer button")].map(e => e.innerText)')
  assert.deepEqual(footer, ["Close", "Export CSV", "Open invoice"])
  assert.match(await evaluate('document.querySelector("dialog[open] footer a[download]").getAttribute("href")'), /^\/api\/v1\/admin\/billing\/partner-invoices\/INV-FIC-202612A\/csv$/)
  await key("Escape", 27)
  await wait('!document.querySelector("dialog[open]")')

  // Import one invoice: a plain refusal at the field, then close with the keyboard.
  await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText === "Import one invoice").click()')
  await wait('document.querySelector("[role=dialog] input")')
  await send("Input.insertText", { text: "not valid" })
  await evaluate('[...document.querySelectorAll("[role=dialog] button")].find(b => b.innerText === "Import invoice").click()')
  await wait('document.querySelector("[role=dialog] [role=alert]")?.innerText.includes("invoice number")')
  await key("Escape", 27)
  await wait('!document.querySelector("[role=dialog]")')

  // One invoice: 50 lines to a page, filters as links, the export beside the heading.
  const invoice = base + "&invoice=INV-FIC-202611A"
  await visit(invoice)
  await wait(text("1–50 of 120 lines · Page 1 of 3"))
  assert.equal(await evaluate('document.querySelectorAll("table tbody tr").length'), 50)
  assert.equal(await evaluate('document.querySelector("a[rel=next]").getAttribute("href")'), "?tab=invoices&invoice=INV-FIC-202611A&page=2")
  assert.equal(await evaluate('document.querySelector("a[download]").innerText'), "Export CSV")
  assert.ok(await evaluate(text("Unknown customer")))
  await fits("lines")
  await visit(invoice + "&page=3&chargeType=cancel")
  await wait(text("No lines match these filters"))
  await visit(invoice + "&chargeType=cancel")
  await wait(text("matching lines"))
  assert.equal(await evaluate('[...document.querySelectorAll("tbody tr td:nth-child(3)")].every(td => td.innerText.startsWith("cancel"))'), true)
  assert.match(await evaluate('document.querySelector("a[download]").getAttribute("href")'), /csv\?chargeType=cancel$/)

  // The comparison: Cannot be checked is neutral, never a warning, and a difference carries no accusation.
  await visit(invoice + "&part=comparison")
  await wait('document.querySelector("tbody button[aria-haspopup=dialog]")')
  assert.ok(await evaluate(text("Matches") + " && " + text("Difference") + " && " + text("Cannot be checked")))
  assert.equal(await evaluate('document.querySelectorAll(".ui-badge-pending, .ui-badge-destructive, .notice-banner-warning, .notice-banner-error").length'), 0)
  await fits("comparison")
  await evaluate('document.querySelectorAll("tbody button[aria-haspopup=dialog]")[1].click()')
  await wait('document.querySelector("dialog[open]")?.innerText.includes("Tolerance")')
  assert.ok(await evaluate('document.querySelector("dialog[open]").innerText.includes("does not say which side is right")'))
  assert.match(await evaluate('document.querySelector("dialog[open] footer a").getAttribute("href")'), /tenant=00000000-0000-4000-8000-000000000101&subscription=fict-sub-1-1/)
  await key("Escape", 27)

  // Unusual costs: the lines behind a change, and no list for a month that is not complete.
  await visit(base + "&view=unusual&month=2026-11-01")
  await wait('document.querySelector("tbody button[aria-haspopup=dialog]")')
  assert.ok(await evaluate(text("not a finding that something is wrong")))
  await fits("unusual")
  await evaluate('document.querySelector("tbody button[aria-haspopup=dialog]").click()')
  await wait('document.querySelector("dialog[open]")?.innerText.includes("Lines behind it")')
  assert.ok(await evaluate('document.querySelector("dialog[open]").innerText.includes("The 25 largest of 32 lines are shown")'))
  assert.ok(await evaluate('document.querySelector("dialog[open]").innerText.includes("cancel · FICT-P3 / 2")'))
  await key("Escape", 27)
  await visit(base + "&view=unusual&month=2026-11-01&state=incomplete")
  await wait(text("Not enough data to compare 11.2026 yet"))
  assert.equal(await evaluate('document.querySelectorAll("table").length'), 0)
  await fits("incomplete month")
  await send("Emulation.setScrollbarsHidden", { hidden: false })
  console.log("Checked Microsoft invoices")
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkPartnerInvoices(await open()) })
}
