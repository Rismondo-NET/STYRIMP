import assert from "node:assert/strict"

// Requests at renewal, with fictional data: the choice in the cart, the Orders drawer and the alerts of Overview.
export async function checkRenewals({ visit, resize, evaluate, wait, send }) {
  const text = selector => `document.querySelector('${selector}')?.innerText ?? ""`
  const button = (label, scope = "document") => `[...${scope}.querySelectorAll("button")].find(b => b.innerText === "${label}")`
  const type = (selector, value) => evaluate(`(() => {
    const field = document.querySelector('${selector}')
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, "${value}")
    field.dispatchEvent(new Event("input", { bubbles: true }))
  })()`)
  const radios = '#request-cart input[type=radio]'
  const checked = `[...document.querySelectorAll('${radios}')].find(r => r.checked)?.parentElement.innerText ?? ""`

  await resize(1440)
  for (const audience of ["admin", "customer"]) {
    await visit(audience + "-licenses?tab=subscriptions")
    // Earlier checks can leave drafts in the browser storage.
    const empty = async () => { await evaluate(`${button("Clear drafts", "document")}?.click()`) }
    const row = name => `[...document.querySelectorAll("tbody tr")].find(r => r.innerText.includes("${name}"))`
    await wait(row("Business Premium"))
    await empty()
    await evaluate(`${button("Request change", row("Business Premium"))}.click()`)
    await wait('document.querySelector("#request-cart .license-console-quantity-stepper input")')
    // The same number of seats offers no choice, because nothing is reduced.
    assert.equal(await evaluate(`document.querySelectorAll('${radios}').length`), 0)
    await type("#request-cart .license-console-quantity-stepper input", "60")
    await wait(`document.querySelectorAll('${radios}').length === 2`)
    assert.ok((await evaluate(checked)).startsWith("At renewal on 09.05.2026"), "fewer seats go to the renewal")
    assert.ok((await evaluate(text("#request-cart fieldset"))).includes(audience === "admin"
      ? "A partner administrator schedules it in Partner Center. Nothing changes at Microsoft before that."
      : "Your partner schedules it in Partner Center. Nothing changes at Microsoft before that."))
    // More seats can only be requested now. The choice returns with the earlier reduction.
    await type("#request-cart .license-console-quantity-stepper input", "70")
    await wait(`document.querySelectorAll('${radios}').length === 0`)
    await type("#request-cart .license-console-quantity-stepper input", "60")
    await evaluate(`document.querySelectorAll('${radios}')[0].click()`)
    await wait(checked + `.startsWith("Now")`)
    await evaluate(`document.querySelectorAll('${radios}')[1].click()`)
    await evaluate(`${button("Review and submit", "document")}.click()`)
    await wait('document.querySelector(".license-review-dialog[open] input[type=radio]:checked")')
    assert.ok(await evaluate('document.querySelector(".license-review-dialog input[type=radio]:checked").parentElement.innerText.startsWith("At renewal on 09.05.2026")'))
    // Keyboard: the group answers the arrow keys.
    await evaluate('document.querySelector(".license-review-dialog fieldset input[type=radio]:checked").focus()')
    await send("Input.dispatchKeyEvent", { type: "keyDown", key: "ArrowUp", code: "ArrowUp", windowsVirtualKeyCode: 38 })
    await send("Input.dispatchKeyEvent", { type: "keyUp", key: "ArrowUp", code: "ArrowUp", windowsVirtualKeyCode: 38 })
    await wait('document.querySelector(".license-review-dialog fieldset input[type=radio]:checked").value === "now"')
    await send("Input.dispatchKeyEvent", { type: "keyDown", key: "ArrowDown", code: "ArrowDown", windowsVirtualKeyCode: 40 })
    await send("Input.dispatchKeyEvent", { type: "keyUp", key: "ArrowDown", code: "ArrowDown", windowsVirtualKeyCode: 40 })
    await wait('document.querySelector(".license-review-dialog fieldset input[type=radio]:checked").value === "renewal"')
    await evaluate('performance.clearMarks()')
    await evaluate(`${button("Submit for approval", 'document.querySelector(".license-review-dialog")')}.click()`)
    await wait('performance.getEntriesByType("mark").some(m => m.name.startsWith("basket "))')
    assert.equal(await evaluate('performance.getEntriesByType("mark").find(m => m.name.startsWith("basket ")).name'),
      'basket [["change_quantity",true,"2026-05-09"]]')

    // A subscription that cannot be changed at renewal says why, and the request goes out without a date.
    await visit(audience + "-licenses?tab=subscriptions")
    await wait(row("Microsoft 365 E3"))
    await empty()
    await evaluate(`${button("Request change", row("Microsoft 365 E3"))}.click()`)
    await type("#request-cart .license-console-quantity-stepper input", "200")
    await wait(text("#request-cart") + '.includes("Automatic renewal is off, so this subscription ends on its own on 15.05.2026.")')
    assert.equal(await evaluate(`document.querySelectorAll('${radios}').length`), 0)
    await evaluate('performance.clearMarks()')
    await evaluate(`${button("Review and submit", "document")}.click()`)
    await evaluate(`${button("Submit for approval", 'document.querySelector(".license-review-dialog")')}.click()`)
    await wait('performance.getEntriesByType("mark").some(m => m.name.startsWith("basket "))')
    assert.equal(await evaluate('performance.getEntriesByType("mark").find(m => m.name.startsWith("basket ")).name'),
      'basket [["change_quantity",false,null]]')
  }

  // Orders: the state, the date and the next step.
  const dialog = 'document.querySelector("dialog[open]")'
  await visit("admin-orders?state=renewals&requestId=renewal-4")
  await wait(dialog)
  const drawer = await evaluate(text("dialog[open]"))
  for (const part of ["Check needed", "At renewal, 15.05.2026", "Automatic renewal was turned off after the request was made.", "Check the subscription in Partner Center"])
    assert.ok(drawer.includes(part), part)
  assert.equal(await evaluate(`!!${button("Approve", dialog)}`), false)
  await evaluate(`${button("Mark as scheduled...", dialog)}.click()`)
  await wait('document.querySelector("dialog[open] textarea")')
  const submit = 'document.querySelector("dialog[open] .modal-footer [type=submit]")'
  assert.equal(await evaluate(submit + ".disabled"), true, "a request that needs a check cannot be marked without a note")
  await evaluate(`(() => {
    const field = document.querySelector("dialog[open] textarea")
    Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value").set.call(field, "Checked in Partner Center.")
    field.dispatchEvent(new Event("input", { bubbles: true }))
  })()`)
  await wait("!" + submit + ".disabled")
  await evaluate(submit + ".click()")
  await wait('document.body.innerText.includes("Request marked as scheduled.")')

  await visit("admin-orders?state=renewals&requestId=renewal-3")
  await wait(dialog)
  assert.ok((await evaluate(text("dialog[open]"))).includes("Schedule this in Partner Center, then mark it as scheduled."))
  await evaluate(`${button("Mark as scheduled...", dialog)}.click()`)
  await wait('document.querySelector("dialog[open] textarea")')
  assert.equal(await evaluate(submit + ".disabled"), false, "a request that does not need a check is marked without a note")
  assert.ok((await evaluate(text("dialog[open]"))).includes("Confirm that you scheduled this change in Partner Center for 20.04.2026."))

  await visit("admin-orders?state=renewals&requestId=renewal-1")
  await wait(dialog)
  assert.equal(await evaluate(`!!${button("Approve", dialog)}`), true, "a waiting request can be approved")
  await visit("admin-orders?state=renewals")
  await wait('document.querySelector("tbody tr")')
  for (const part of ["Waiting for approval", "Due soon", "Due", "Check needed", "Cannot be confirmed", "At renewal, 09.05.2026"])
    assert.ok(await evaluate(`document.querySelector("tbody").innerText.includes("${part}")`), part)

  await visit("customer-orders?state=renewals&requestId=renewal-2")
  await wait(dialog)
  const customer = await evaluate(text("dialog[open]"))
  assert.ok(customer.includes("Due soon") && customer.includes("Nothing changes at Microsoft before that."))
  assert.ok(!customer.includes("Partner Center, then mark it as scheduled"))

  // Overview: staff see what is due and what needs a check.
  await visit("admin-overview?customerId=cust-1&state=renewals")
  await wait('document.querySelector("#attention")')
  const alerts = await evaluate(text("main"))
  for (const part of ["2 renewal requests need a check.", "1 renewal request is due. Schedule it in Partner Center, then mark it as scheduled.", "1 renewal request is due soon."])
    assert.ok(alerts.includes(part), part)
  await visit("dashboard?state=renewals")
  await wait('document.querySelector("#attention")')
  assert.ok(!(await evaluate(text("main"))).includes("renewal request"), "customers get no renewal alerts")
}
