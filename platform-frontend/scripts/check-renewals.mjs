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
  // The body the console would send for the one draft in the cart.
  const sent = async () => JSON.parse(await evaluate('performance.getEntriesByType("mark").find(m => m.name.startsWith("basket ")).name.slice(7)'))[0]
  const choose = (selector, value) => evaluate(`(() => {
    const field = document.querySelector('${selector}')
    Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, "value").set.call(field, "${value}")
    field.dispatchEvent(new Event("change", { bubbles: true }))
  })()`)
  const refresh = seats => evaluate(`window.dispatchEvent(new CustomEvent("preview-seats", { detail: { "pc-sub-business-premium": ${seats} } }))`)
  const changed = 'document.querySelector("#request-cart [role=alert]")?.innerText.includes("This request changed since you prepared it.")'
  const submitDisabled = '[...document.querySelectorAll("button")].find(b => b.innerText === "Review and submit").disabled'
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
    await type("#request-cart .license-console-quantity-stepper input", "70")
    await wait('document.querySelector("#request-cart")?.innerText.includes("2 added seats")')
    assert.match(await evaluate(text("#request-cart")), /per month/)
    await type("#request-cart .license-console-quantity-stepper input", "60")
    assert.doesNotMatch(await evaluate(text("#request-cart")), /per month/)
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
    const body = await sent()
    assert.equal(body.actionType, "change_quantity")
    assert.equal(body.requestedQuantity, 60)
    assert.equal(body.atRenewal, true)
    assert.equal(body.renewalDate, "2026-05-09")

    // With auto-renew off, a seat reduction goes out without a renewal date.
    await visit(audience + "-licenses?tab=subscriptions")
    await wait(row("Microsoft 365 E3"))
    await empty()
    await evaluate(`${button("Request change", row("Microsoft 365 E3"))}.click()`)
    await type("#request-cart .license-console-quantity-stepper input", "200")
    await wait(text("#request-cart") + '.includes("A seat reduction at renewal requires auto-renew to be on.")')
    assert.equal(await evaluate(`document.querySelectorAll('${radios}').length`), 0)
    await evaluate('performance.clearMarks()')
    await evaluate(`${button("Review and submit", "document")}.click()`)
    await evaluate(`${button("Submit for approval", 'document.querySelector(".license-review-dialog")')}.click()`)
    await wait('performance.getEntriesByType("mark").some(m => m.name.startsWith("basket "))')
    const now = await sent()
    assert.equal(now.requestedQuantity, 200)
    assert.equal("atRenewal" in now || "renewalDate" in now, false)

    // A cancellation sends no number of seats, although the cart still holds the current number.
    await visit(audience + "-licenses?tab=subscriptions")
    await wait(row("Business Premium"))
    await empty()
    await evaluate(`${button("Request change", row("Business Premium"))}.click()`)
    await wait('document.querySelector("#request-cart select")')
    await choose("#request-cart select", "cancel")
    await wait(`document.querySelectorAll('${radios}').length === 2`)
    assert.ok((await evaluate(checked)).startsWith("Now"), "a cancellation starts now")
    await evaluate(`document.querySelectorAll('${radios}')[1].click()`)
    await evaluate('performance.clearMarks()')
    await evaluate(`${button("Review and submit", "document")}.click()`)
    await evaluate(`${button("Submit for approval", 'document.querySelector(".license-review-dialog")')}.click()`)
    await wait('performance.getEntriesByType("mark").some(m => m.name.startsWith("basket "))')
    const cancel = await sent()
    assert.equal(cancel.actionType, "cancel")
    assert.equal(cancel.atRenewal, true)
    assert.equal(cancel.renewalDate, "2026-05-09")
    assert.equal("requestedQuantity" in cancel || "requestedSeatDelta" in cancel, false)

    // 60 of 68 seats at renewal is never sent as an increase after the inventory fell to 50.
    await visit(audience + "-licenses?tab=subscriptions")
    await wait(row("Business Premium"))
    await empty()
    await evaluate(`${button("Request change", row("Business Premium"))}.click()`)
    await type("#request-cart .license-console-quantity-stepper input", "60")
    await wait(`document.querySelectorAll('${radios}').length === 2`)
    assert.ok((await evaluate(checked)).startsWith("At renewal on 09.05.2026"))
    await refresh(50)
    await wait(changed)
    const warning = await evaluate(text("#request-cart [role=alert]"))
    assert.ok(warning.includes("The subscription now has 50 seats, it had 68."), warning)
    assert.ok(warning.includes("would no longer reduce the seats at renewal"), warning)
    assert.equal(await evaluate(submitDisabled), true, "an unconfirmed change is not sent")
    // The person's own edit does not confirm it.
    await type("#request-cart .license-console-quantity-stepper input", "49")
    assert.ok(await evaluate(changed), "an edit leaves the notice open")
    // A refresh that restores the first state needs no confirmation.
    await refresh(68)
    await type("#request-cart .license-console-quantity-stepper input", "60")
    await wait("!" + changed)
    assert.equal(await evaluate(submitDisabled), false)
    // A change while the review dialog is open blocks the submit button and says what changed.
    await evaluate(`${button("Review and submit", "document")}.click()`)
    await wait('document.querySelector(".license-review-dialog[open]")')
    await refresh(50)
    await wait('document.querySelector(".license-review-dialog [role=alert]")?.innerText.includes("The subscription now has 50 seats, it had 68.")')
    const dialogSubmit = 'document.querySelector(".license-review-dialog .modal-footer .ui-button-default")'
    assert.equal(await evaluate(dialogSubmit + ".disabled"), true)
    await evaluate(`${button("Cancel", 'document.querySelector(".license-review-dialog")')}.click()`)
    // The draft survives a reload and is checked against the new inventory.
    await refresh(68)
    await wait("!" + changed)
    await visit(audience + "-licenses?tab=subscriptions&inventory=fell")
    await wait(row("Business Premium"))
    await wait(changed)
    assert.ok((await evaluate(text("#request-cart [role=alert]"))).includes("The subscription now has 50 seats, it had 68."))
    assert.equal(await evaluate(submitDisabled), true)
    // Confirming takes the request as it is now: an immediate seat change, no longer at renewal.
    await evaluate(`${button("Confirm changed request", 'document.querySelector("#request-cart")')}.click()`)
    await wait("!" + changed)
    assert.equal(await evaluate(`document.querySelectorAll('${radios}').length`), 0)
    await evaluate('performance.clearMarks()')
    await evaluate(`${button("Review and submit", "document")}.click()`)
    await wait('document.querySelector(".license-review-dialog[open]")')
    const summary = await evaluate(text(".license-review-dialog"))
    assert.ok(summary.includes("50 seats") && !summary.includes("68 seats"), summary)
    assert.ok(summary.includes("Adds 10 seats to the current 50. This is requested for now, not for the renewal."), summary)
    await evaluate(`${button("Submit for approval", 'document.querySelector(".license-review-dialog")')}.click()`)
    await wait('performance.getEntriesByType("mark").some(m => m.name.startsWith("basket "))')
    const increase = await sent()
    assert.equal(increase.requestedQuantity, 60)
    assert.equal("atRenewal" in increase || "renewalDate" in increase, false)
  }

  // Orders: the state, the date and the next step.
  const dialog = 'document.querySelector("dialog[open]")'
  await visit("admin-orders?state=renewals&requestId=renewal-4")
  await wait(dialog)
  const drawer = await evaluate(text("dialog[open]"))
  for (const part of ["Check needed", "At renewal, 15.05.2026", "Automatic renewal was turned off after the request was made.", "Check the subscription in Partner Center"])
    assert.ok(drawer.includes(part), part)
  assert.equal(await evaluate(`!!${button("Approve", dialog)}`), false)
  assert.equal(await evaluate(`!!${button("Could not complete...", dialog)}`), true, "an approved renewal in review can be closed")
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

  // What the person can do follows the state and the stored status, not the date.
  const buttons = async id => {
    await visit("admin-orders?state=renewals&requestId=" + id)
    await wait(dialog)
    return { reject: await evaluate(`!!${button("Reject...", dialog)}`), approve: await evaluate(`!!${button("Approve", dialog)}`),
      schedule: await evaluate(`!!${button("Mark as scheduled...", dialog)}`), text: await evaluate(text("dialog[open]")) }
  }
  assert.match((await buttons("renewal-2")).text, /Set the end of term to Cancel/)
  assert.match((await buttons("renewal-7")).text, /Renews with 40 seats/)
  const review = await buttons("renewal-5")
  assert.deepEqual([review.reject, review.approve, review.schedule], [true, false, true], "waiting and in review")
  const unconfirmed = await buttons("renewal-10")
  assert.deepEqual([unconfirmed.reject, unconfirmed.approve, unconfirmed.schedule], [true, false, false], "waiting and not confirmed")
  assert.ok(unconfirmed.text.includes("Sync licenses to confirm the details."))
  const approvedUnconfirmed = await buttons("renewal-6")
  assert.deepEqual([approvedUnconfirmed.reject, approvedUnconfirmed.approve, approvedUnconfirmed.schedule], [false, false, false], "approved and not confirmed")
  assert.ok(approvedUnconfirmed.text.includes("Sync licenses to confirm the details."))
  const dueWaiting = await buttons("renewal-9")
  assert.ok(dueWaiting.text.includes("Approve or reject this request.") && !dueWaiting.text.includes("Schedule this in Partner Center"), "due, but not approved yet")
  assert.deepEqual([dueWaiting.reject, dueWaiting.approve, dueWaiting.schedule], [true, true, false])

  await visit("admin-orders?state=renewals&requestId=renewal-1")
  await wait(dialog)
  assert.equal(await evaluate(`!!${button("Approve", dialog)}`), true, "a waiting request can be approved")
  await visit("admin-orders?state=renewals")
  await wait('document.querySelector("tbody tr")')
  for (const part of ["Waiting for approval", "Due soon", "Due", "Check needed", "Cannot be confirmed", "At renewal, 09.05.2026"])
    assert.ok(await evaluate(`document.querySelector("tbody").innerText.includes("${part}")`), part)

  // An approved renewal is no order.
  await visit("admin-orders?state=renewals")
  await wait('document.querySelector("tbody tr")')
  const categories = await evaluate(text('[aria-label="Request status"]'))
  assert.ok(categories.includes("Approved") && !categories.includes("To order"), categories)
  assert.ok((await evaluate(text(".autopilot-stats"))).includes("approved") && !(await evaluate(text(".autopilot-stats"))).includes("to order"))
  await visit("customer-orders?state=renewals&licenses=disabled")
  await wait('document.querySelector("tbody tr")')
  assert.ok((await evaluate(text('[aria-label="Request status"]'))).includes("Awaiting order"), "Azure has no renewals and keeps the order wording")

  await visit("customer-orders?state=renewals&requestId=renewal-2")
  await wait(dialog)
  const customer = await evaluate(text("dialog[open]"))
  assert.ok(customer.includes("Due soon") && customer.includes("Nothing changes at Microsoft before that."))
  assert.ok(!customer.includes("Partner Center, then mark it as scheduled"))
  assert.doesNotMatch(customer, /paid extended term/)
  await visit("customer-orders?state=renewals&requestId=renewal-7")
  await wait(dialog)
  assert.doesNotMatch(await evaluate(text("dialog[open]")), /Partner Center check|Renews with 40 seats/)

  // Overview: staff see what is due and what needs a check.
  await visit("admin-overview?customerId=cust-1&state=renewals")
  await wait('document.querySelector("#attention")')
  const alerts = await evaluate(text("main"))
  // Requests that cannot be confirmed count by their date: renewal-11 has passed, renewal-12 is due within a week.
  for (const part of ["3 renewal requests need a check. Review them in Orders.", "2 renewal requests are due today. Review them in Orders.", "2 renewal requests are due within 7 days. Review them in Orders."])
    assert.ok(alerts.includes(part), part)
  assert.ok(!alerts.includes("Schedule it in Partner Center"), "alerts also count requests that wait for approval")
  await visit("dashboard?state=renewals")
  await wait('document.querySelector("#attention")')
  assert.ok(!(await evaluate(text("main"))).includes("renewal request"), "customers get no renewal alerts")
}

export async function checkApprovedVisible({ visit, resize, scheme, evaluate, wait }) {
  const hint = "Partner Center already shows this change"
  const drawer = 'document.querySelector("dialog[open]")'
  const chip = `document.querySelector('tbody [title="${hint}"]')`
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [390, 690, 1440]) {
      await resize(width)
      await visit("admin-orders?state=renewals&requestId=visible-seats")
      await wait(drawer)
      const details = await evaluate(drawer + ".innerText")
      assert.match(details, /Checked\s+\d{2}\.\d{2}\.\d{4}, \d{2}:\d{2}/)
      for (const value of [hint, "14 seats", "Mark completed..."])
        assert.ok(details.includes(value), theme + " " + width + " " + value)
      assert.ok(await evaluate(`${drawer}.scrollWidth <= ${drawer}.clientWidth && document.documentElement.scrollWidth <= innerWidth`))
      assert.doesNotMatch(details, /Approved, to order/)
      await wait(chip)
      assert.equal(await evaluate(chip + ".innerText"), "Already visible")
    }
  }
  // Control the fictional page response while a retry is in flight.
  await evaluate(`(() => {
    const json = Response.json
    Response.json = (page, init) => {
      if (!page.items) return json(page, init)
      if (window.failRead) return new Response(null, {status:503})
      for (const row of [...page.items, page.linked]) {
        if (row?.alreadyVisible) row.alreadyVisible.readAt = window.readAt
      }
      const result = json(page, init)
      return window.holdRead ? new Promise(resolve => { window.releaseRead = () => resolve(result) }) : result
    }
    window.failRead = true
    window.dispatchEvent(new Event('focus'))
  })()`)
  await wait(`!${chip} && document.body.innerText.includes("Retry page")`)
  await evaluate(`window.failRead = false; window.holdRead = true; window.readAt = new Date(Date.now()-60000).toISOString(); window.dispatchEvent(new Event("focus"))`)
  await wait("window.releaseRead")
  assert.equal(await evaluate("!!" + chip), false)
  await evaluate("window.holdRead = false; window.releaseRead()")
  await wait(chip)
  // The next response is about to turn 48 hours old. Without another read,
  // both the chip and the drawer must lose the hint.
  await evaluate('window.readAt = new Date(Date.now()-48*3600000+1200).toISOString(); window.dispatchEvent(new Event("focus"))')
  await wait(`${drawer}.innerText.includes(new Date(window.readAt).toLocaleDateString("de-AT",{timeZone:"Europe/Vienna",day:"2-digit",month:"2-digit",year:"numeric"}))`)
  await wait(`!${chip} && !${drawer}.innerText.includes("${hint}")`)
  await evaluate('window.readAt = new Date(Date.now()-60000).toISOString(); window.dispatchEvent(new Event("focus"))')
  await wait(chip)
  await evaluate(`Array.from(${drawer}.querySelectorAll('button')).find(b => b.innerText === "Mark completed...").click()`)
  await wait('document.querySelector("dialog[open] textarea")')
  assert.ok((await evaluate(drawer + ".innerText")).includes(hint))
  await evaluate('window.readAt = new Date().toISOString(); window.dispatchEvent(new Event("focus"))')
  await wait(`${drawer}.innerText.includes(new Date(window.readAt).toLocaleTimeString("de-AT",{timeZone:"Europe/Vienna",hour:"2-digit",minute:"2-digit"}))`)
  await evaluate('document.querySelector("dialog[open] .modal-footer [type=submit]").click()')
  await wait('document.body.innerText.includes("Request marked as completed.")')
  assert.ok(await evaluate('performance.getEntriesByName("completion "+window.readAt).length > 0'))
  await visit("customer-orders?state=renewals&requestId=visible-seats")
  await wait(drawer)
  assert.doesNotMatch(await evaluate("document.body.innerText"), /Already visible|Partner Center already shows|Mark completed/)
  await scheme("light")
}

// Exercise only the fictional console. The preview records would-be submissions as performance marks.
export async function checkRenewalPlanner({ visit, resize, scheme, evaluate, wait }) {
  const row = name => `[...document.querySelectorAll("tbody tr")].find(r => r.innerText.includes("${name}"))`
  const plan = name => `[...${row(name)}.querySelectorAll('button')].find(b => b.innerText === "Record renewal request")`
  const dialog = 'document.querySelector(".license-review-dialog[open]")'
  const sent = 'performance.getEntriesByType("mark").filter(m => m.name.startsWith("basket "))'
  const path = "admin-licenses?customerId=cust-1&tab=subscriptions&renewal=60"
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    await visit(path)
    await evaluate(`localStorage.removeItem("styrimp-theme"); document.documentElement.removeAttribute("data-theme")`)
    for (const width of [1440, 690, 390]) {
      await resize(width)
      await wait(row("Business Premium"))
      await evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))")
      assert.equal(await evaluate('[...document.querySelectorAll("tbody [role=status]")].filter(el => el.ariaLabel === "End of term" || el.innerText.includes("Checked")).length'), 0)
      await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText === "Check again" && !b.disabled).click()')
      const body = await evaluate('document.querySelector("tbody").innerText')
      for (const label of ["Renews with changes (64 seats)", "Checked 20.04.2026", "Extended service term", "Not recorded", "Unknown", "Out of date"])
        assert.ok(body.includes(label), label + " at " + width)
      assert.ok(await evaluate(`${row("Business Premium")}.innerText.includes("63")`))
      assert.ok(await evaluate(`${row("Microsoft 365 E3")}.querySelector("a").href.includes("customerId=cust-1&requestId=action-1")`))
      assert.equal(await evaluate(`!!${plan("Microsoft 365 E3")} || !!${plan("Fictional Studio")}`), false)
      assert.ok(await evaluate("document.documentElement.scrollWidth <= innerWidth"))
      await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText.startsWith("Columns ")).click()')
      await wait('document.querySelector("dialog[open]")?.ariaLabel === "Edit columns"')
      const columns = await evaluate('document.querySelector("dialog[open] article").innerText')
      for (const label of ["End of term", "Seats last month", "Open request"]) assert.ok(columns.includes(label))
      await evaluate('document.querySelector("dialog[open] button[aria-label=Close]").click()')
      await wait('!document.querySelector("dialog[open]")')
      await evaluate(`${row("Business Premium")}.querySelector('[aria-haspopup=dialog]').click()`)
      await wait('document.querySelector("dialog[open]")?.innerText.includes("Seats last month")')
      assert.ok(await evaluate(`!!document.querySelector('dialog[open] [role=status][aria-label="End of term"]')`))
      await evaluate('document.querySelector("dialog[open] button[aria-label=Close]").click()')
      await wait('!document.querySelector("dialog[open]")')
      await evaluate(`${plan("Business Premium")}.click()`)
      await wait(dialog)
      assert.ok(await evaluate(dialog + '.innerText.includes("At renewal on 09.05.2026")'))
      assert.equal(await evaluate(dialog + '.querySelector("input").value'), "68")
      assert.equal(await evaluate(dialog + '.querySelector("select").value'), "change_quantity")
      assert.ok(await evaluate(dialog + '.querySelector(".modal-footer .ui-button-default").disabled'))
      assert.ok(await evaluate(dialog + '.scrollWidth <= ' + dialog + '.clientWidth'))
      await evaluate(dialog + '.querySelector(".modal-footer button").click()')
      await wait("!" + dialog)
      assert.equal(await evaluate(sent + ".length"), 0)
    }
  }
  await evaluate(`${plan("Business Premium")}.click()`)
  await wait(dialog)
  await evaluate(`(() => {
    const field = ${dialog}.querySelector("input")
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, "61")
    field.dispatchEvent(new Event("input", { bubbles: true }))
  })()`)
  await evaluate(dialog + '.querySelector(".modal-footer .ui-button-default").click()')
  await wait(sent + ".length === 1")
  const [request] = JSON.parse(await evaluate(sent + "[0].name.slice(7)"))
  assert.equal(request.atRenewal, true)
  assert.equal(request.renewalDate, "2026-05-09")
  assert.equal(request.requestedQuantity, 61)
  await wait(`${row("Business Premium")}.innerText.includes("View open request")`)
  assert.equal(await evaluate(`!!${plan("Business Premium")}`), false)
  await wait(`document.activeElement === ${row("Business Premium")}.querySelector('[aria-haspopup=dialog]')`)
  await visit(path.replace("cust-1", "cust-preview-2"))
  await wait(row("Microsoft 365 E3"))
  assert.ok(await evaluate(`${row("Microsoft 365 E3")}.innerText.includes("Open request · Customer suspended")`))
  assert.equal(await evaluate(`!!${row("Microsoft 365 E3")}.querySelector("a")`), false)
  await visit(path.replace("&renewal=60", ""))
  await wait(row("Business Premium"))
  await evaluate('history.pushState(null, "", location.href + "&renewal=60")')
  await wait(plan("Business Premium"))
  await evaluate(`${plan("Business Premium")}.click()`)
  await wait(dialog)
  await evaluate("history.back()")
  await wait("!" + dialog)
  await evaluate("history.forward()")
  await wait(plan("Business Premium"))
  assert.equal(await evaluate("!!" + dialog), false)
  for (const change of ["changed-offer", "changed-sku"]) {
    await evaluate(`${plan("Business Premium")}.click()`)
    await wait(dialog)
    await evaluate(`history.pushState(null, "", location.href + "&state=${change}")`)
    await wait(dialog + '.innerText.includes("The subscription changed")')
    assert.ok(await evaluate(dialog + '.querySelector(".modal-footer .ui-button-default").disabled'))
    await evaluate(dialog + '.querySelector(".modal-footer button").click()')
    await wait("!" + dialog)
    await evaluate("history.back()")
    await wait('!location.search.includes("changed-")')
  }
  await visit(path + "&basket=mixed&state=changed-offer")
  await wait('document.querySelector("#request-cart [role=alert]")?.innerText.includes("Remove the draft and add the subscription again")')
  assert.ok(await evaluate('[...document.querySelectorAll("#request-cart button")].find(b => b.innerText === "Review and submit").disabled'))
  await evaluate('[...document.querySelectorAll("#request-cart button")].find(b => b.innerText === "Clear drafts").click()')
  await visit(path + "&mode=view_only")
  await wait(row("Business Premium"))
  assert.ok(await evaluate('document.querySelector("tbody").innerText.includes("Requests are unavailable")'))
  assert.equal(await evaluate(`!!${plan("Business Premium")}`), false)
  await visit("customer-licenses?tab=subscriptions&renewal=30")
  await wait(row("Business Premium"))
  assert.doesNotMatch(await evaluate('document.querySelector("main").innerText'), /End of term|Seats last month|Record renewal request|View open request/)
  await resize(1440)
  await scheme("light")
}

export async function checkReopen({ visit, resize, scheme, evaluate, wait, send }) {
  const drawer = 'document.querySelector("dialog[open]")'
  const field = 'document.querySelector("dialog[open] textarea")'
  const submit = 'document.querySelector("dialog[open] [type=submit]")'
  const row = `[...document.querySelectorAll("tbody tr")].find(r => r.innerText.includes("Fictional Sketch"))`
  const choose = label => evaluate(`[...document.querySelectorAll('[aria-label="Request status"] button')].find(b => b.innerText.startsWith("${label}")).click()`)
  const enter = async () => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: type === "keyDown" ? "\r" : "" })
  }
  async function decide(label, reason) {
    await wait(field)
    assert.ok(await evaluate(`${field}.required && ${field}.labels[0].innerText.includes("${label}") && ${submit}.disabled`))
    assert.ok(await evaluate(`${drawer}.scrollWidth <= ${drawer}.clientWidth && document.documentElement.scrollWidth <= innerWidth`))
    await evaluate(field + ".focus()")
    await send("Input.insertText", { text: "   " })
    assert.ok(await evaluate(submit + ".disabled"))
    await send("Input.insertText", { text: reason })
    await wait("!" + submit + ".disabled")
    await evaluate(submit + ".focus()")
    await enter()
    await wait("!" + drawer)
  }
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [690, 1440]) {
      await resize(width)
      await visit("admin-orders?state=renewals&customerId=cust-1")
      await wait(row)
      await evaluate(`[...${row}.querySelectorAll('button')].find(b => b.innerText === "Mark completed...").click()`)
      await wait(field)
      await evaluate(submit + ".click()")
      await wait('document.body.innerText.includes("Request marked as completed.")')
      await choose("Completed")
      const reopen = `${row}?.querySelector('[aria-label="Reopen request... for Fictional Sketch"]')`
      await wait(reopen)
      await evaluate(reopen + ".focus()")
      await enter()
      await decide("Reason for reopening", "Check the total again.")
      await wait('document.body.innerText.includes("Request reopened.")')
      await choose("Open")
      await wait(`${row}?.innerText.includes("Reopened")`)
      await evaluate(`${row}.querySelector('[aria-haspopup=dialog]').click()`)
      await wait(`${drawer}?.innerText.includes("Check the total again.")`)
      assert.doesNotMatch(await evaluate(drawer + ".innerText"), /Already visible|Confirmed by Partner Center/)
      assert.ok(await evaluate(`${drawer}.scrollWidth <= ${drawer}.clientWidth`))
      await evaluate(`${drawer}.querySelector('[aria-label="Could not complete... request for Fictional Sketch"]').click()`)
      await decide("Reason the request could not be completed", "Choose another offer.")
      await wait('document.body.innerText.includes("Request closed.")')
      await choose("Rejected")
      await wait(`${row}?.innerText.includes("Could not complete")`)
    }
  }
  // Purchases have no subscription outcome to verify.
  await visit("admin-orders?customerId=cust-1")
  const purchase = `[...document.querySelectorAll("tbody tr")].find(r => r.innerText.includes("Microsoft Teams Premium"))`
  await wait(purchase)
  // The estimate is in the details. Approving in the list stays one click.
  await evaluate(`${purchase}.querySelector("button[aria-haspopup=dialog]").click()`)
  await wait(`${drawer}?.innerText.includes("Price list 04.2026")`)
  assert.match(await evaluate(drawer + ".innerText"), /Estimated today[\s\S]*300,00 per month/)
  await evaluate(`${drawer}.close()`)
  await evaluate(`[...${purchase}.querySelectorAll('button')].find(b => b.innerText === "Approve").click()`)
  await wait('document.body.innerText.includes("Request approved.")')
  await evaluate(`[...${purchase}.querySelectorAll('button')].find(b => b.innerText === "Mark completed...").click()`)
  await wait(field)
  await evaluate(submit + ".click()")
  await wait('document.body.innerText.includes("Request marked as completed.")')
  await choose("Completed")
  const reopenBuy = `${purchase}?.querySelector('[aria-label="Reopen request... for Microsoft Teams Premium"]')`
  await wait(reopenBuy)
  await evaluate(reopenBuy + ".click()")
  await wait(field)
  assert.match(await evaluate(drawer + ".innerText"), /First check in Partner Center that this order does not already exist/)
  await scheme("light")
}
