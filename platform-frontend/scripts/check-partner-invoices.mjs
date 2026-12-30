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
  assert.equal(await evaluate('[...document.querySelectorAll("table th")].some(th => th.innerText === "Comparison")'), false)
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

  // Import one invoice stands directly left of Check now.
  assert.deepEqual(await evaluate('(() => { const all = [...document.querySelectorAll("button")]; const i = all.findIndex(b => b.innerText === "Import one invoice"); return [all[i + 1]?.innerText, all[i].nextElementSibling === all[i + 1]] })()'), ["Check now", true])

  // Import one invoice: a plain refusal at the field, then close with the keyboard.
  await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText === "Import one invoice").click()')
  await wait('document.querySelector("[role=dialog] input")')
  await send("Input.insertText", { text: "not valid" })
  await evaluate('[...document.querySelectorAll("[role=dialog] button")].find(b => b.innerText === "Import invoice").click()')
  await wait('document.querySelector("[role=dialog] [role=alert]")?.innerText.includes("invoice number")')
  await key("Escape", 27)
  await wait('!document.querySelector("[role=dialog]")')

  // One invoice: 50 lines load with the page, the next 50 near the bottom, filters as a form, the export beside the heading.
  const invoice = base + "&invoice=INV-FIC-202611A"
  const rows = 'document.querySelectorAll("table tbody tr").length'
  const toEnd = 'window.scrollTo(0, document.body.scrollHeight)'
  await visit(invoice)
  await wait(text("50 of 120 lines loaded"))
  assert.equal(await evaluate(rows), 50)
  assert.equal(await evaluate('document.querySelectorAll("a[rel=next], a[rel=prev]").length'), 0)
  assert.equal(await evaluate('[...document.querySelectorAll("button")].some(b => b.innerText.startsWith("Load ") && b.innerText.endsWith(" more lines"))'), false)
  assert.equal(await evaluate('document.querySelector("a[download]").innerText'), "Export CSV")
  assert.ok(await evaluate(text("Unknown customer")))
  assert.ok(await evaluate('[...document.querySelectorAll("tbody tr td:nth-child(3)")].some(td => td.innerText.startsWith("Billing period charge") && td.innerText.includes("cycleCharge"))'))
  assert.ok(await evaluate('[...document.querySelectorAll("tbody tr td:nth-child(3)")].some(td => td.innerText.startsWith("FictionalSurcharge"))'))
  assert.deepEqual(await evaluate('[...document.querySelectorAll("select[name=chargeType] option")].slice(0, 2).map(o => o.innerText)'), ["All charges", "Billing period charge"])
  await evaluate(toEnd)
  await wait(text("100 of 120 lines loaded"))
  assert.equal(await evaluate(rows), 100)
  await evaluate(toEnd)
  await wait(text("120 of 120 lines loaded") + " && " + text("End of lines."))
  assert.equal(await evaluate(rows), 120)
  assert.equal(await evaluate("document.scrollingElement.scrollTop > 0"), true, "the position stays where it was")
  await fits("lines")
  await visit(invoice + "&chargeType=convert")
  await wait(text("No lines match these filters"))
  assert.equal(await evaluate('document.querySelector("select[name=chargeType]").value'), "convert")
  await visit(invoice + "&chargeType=cancelImmediate")
  await wait(text("matching lines loaded"))
  assert.equal(await evaluate('[...document.querySelectorAll("tbody tr td:nth-child(3)")].every(td => td.innerText.startsWith("Cancellation") && td.innerText.includes("cancelImmediate"))'), true)
  assert.equal(await evaluate('document.querySelector("select[name=chargeType]").value'), "cancelImmediate")
  assert.match(await evaluate('document.querySelector("a[download]").getAttribute("href")'), /csv\?chargeType=cancelImmediate$/)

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
  assert.ok(await evaluate('document.querySelector("dialog[open]").innerText.includes("Cancellation") && document.querySelector("dialog[open]").innerText.includes("Cancellation · FICT-P3 / 2") && document.querySelector("dialog[open]").innerText.includes("cancelImmediate")'))
  await key("Escape", 27)
  await visit(base + "&view=unusual&month=2026-11-01&state=incomplete")
  await wait(text("Not enough data to compare 11.2026 yet"))
  assert.equal(await evaluate('document.querySelectorAll("table").length'), 0)
  await fits("incomplete month")
  await visit(base + "&view=unusual&state=listError")
  await wait(text("Invoices could not be loaded"))
  assert.equal(await evaluate(text("No closed month to look at yet")), false)

  // Exercise manual paging in a browser without the observer, including a failed page and a replaced invoice.
  await send("Page.enable")
  const { identifier } = await send("Page.addScriptToEvaluateOnNewDocument", { source: "delete window.IntersectionObserver" })
  const more = '[...document.querySelectorAll("button")].find(b => b.innerText === "Load 50 more lines")'
  try {
    await visit(invoice + "&state=retry")
    await wait(more)
    await evaluate(more + ".click()")
    await wait(text("Retry loading lines"))
    assert.equal(await evaluate(rows), 50)
    await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText === "Retry loading lines").click()')
    await wait(text("100 of 120 lines loaded"))
    assert.equal(await evaluate(rows), 100)
    await visit(invoice + "&state=replaced")
    await wait(more)
    await evaluate("window.originalImport = true; " + more + ".click()")
    await wait("document.body && !window.originalImport && " + text("50 of 120 lines loaded"))
    assert.equal(await evaluate(rows), 50)
  } finally {
    await send("Page.removeScriptToEvaluateOnNewDocument", { identifier })
  }
  await send("Emulation.setScrollbarsHidden", { hidden: false })
  console.log("Checked Microsoft invoices")
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkPartnerInvoices(await open()) })
}
