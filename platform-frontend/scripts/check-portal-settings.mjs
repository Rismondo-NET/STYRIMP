import assert from "node:assert/strict"

export async function checkPortalSettings({ resize, visit, evaluate, wait }) {
  const button = name => `[...document.querySelectorAll("button")].find(b => b.innerText === "${name}")`
  const click = selector => evaluate(`document.querySelector('${selector}').click()`)
  const noSelection = async () => assert.equal(await evaluate('document.querySelectorAll("[data-selection]").length'), 0)
  const search = async text => {
    await wait('document.querySelector("tbody tr")')
    await evaluate(`(() => {
      const field = document.querySelector('input[aria-label="Search people"], input[aria-label="Search customers"]')
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, "${text}")
      field.dispatchEvent(new Event("input", { bubbles: true }))
    })()`)
    await wait('document.querySelectorAll("tbody tr").length === 1')
  }
  await resize(1440)
  await visit("customer-devices?role=viewer")
  await wait('document.querySelector("tbody tr")')
  await noSelection()
  assert.ok(await evaluate(`!${button("Register device")} && !${button("Upload CSV")}`))
  await visit("flytimp")
  await wait('document.querySelector("tbody tr")')
  await noSelection()
  assert.equal(await evaluate('document.querySelectorAll("tbody tr:first-child td").length'), 6)
  assert.ok(await evaluate('document.querySelector("h1").compareDocumentPosition(document.querySelector(".settings-path")) & 4'))
  assert.equal(await evaluate('getComputedStyle(document.querySelector("tbody td")).paddingLeft'), "16px")
  await visit("pricing")
  await search("Germany")
  await click("tbody button[aria-haspopup=dialog]")
  await wait('document.querySelector("dialog[open] .customer-prices")')
  assert.equal(await evaluate('document.querySelector("dialog .customer-prices input[inputmode=decimal]").value'), "0")
  await click("dialog[open] .customer-prices button[type=button]")
  await wait('!document.querySelector("dialog[open]")')
  await visit("customer-sign-in?mode=shared&admin_consent=True")
  const switches = 'document.querySelectorAll("input[aria-label^=\\"Customer sign-in for Contoso\\"]")'
  await wait(switches + ".length === 2")
  assert.ok(await evaluate('document.body.innerText.includes("Not verified") && document.body.innerText.includes("May be from an earlier app")'))
  await evaluate(switches + "[0].click()")
  await wait(button("Turn off sign-in"))
  await evaluate(button("Turn off sign-in") + ".click()")
  await wait(`[...${switches}].every(input => !input.checked && !input.disabled)`)
  await click("tbody button[aria-haspopup=dialog]")
  await wait('document.querySelector("dialog[open]")?.innerText.includes("Turn on sign-in first")')
  assert.ok(await evaluate(`!document.querySelector('[aria-label^="Copy consent link"]')`))
  await click("dialog[open] header button")
  await wait('!document.querySelector("dialog[open]")')
  await evaluate(switches + "[1].click()")
  await wait(button("Turn on sign-in"))
  await evaluate(button("Turn on sign-in") + ".click()")
  await wait(`[...${switches}].every(input => input.checked && !input.disabled)`)
  await wait(`document.querySelector('[aria-label="Copy consent link"]')`)
  await visit("customer?customerId=cust-1&state=missing")
  await wait('document.querySelector("input[aria-label^=\\"Customer sign-in for\\"]")?.disabled')
  await visit("customer?customerId=cust-1")
  await search("noah@")
  assert.ok(await evaluate('document.querySelector("tbody").innerText.includes("Noah")'))
  await visit("customer?customerId=cust-1&state=inventory")
  await wait('document.querySelector("table[aria-rowcount=\\"1001\\"]")')
  assert.ok(await evaluate('document.querySelectorAll("tbody tr").length < 100'))
  await search("person999@")
  assert.ok(await evaluate('document.querySelector("tbody").innerText.includes("Person 999")'))
  for (const width of [690, 390]) {
    await resize(width)
    await visit("customer-sign-in?mode=ready")
    await wait('document.querySelector("tbody input[role=switch]")')
    await noSelection()
    const guests = 'document.querySelector("label input[role=switch]")'
    for (const next of ["off", "on"]) {
      assert.equal(await evaluate(guests + ".checked"), next === "off")
      await evaluate(guests + ".click()")
      await wait(`${button(`Turn ${next} new guests`)}`)
      await evaluate(button(`Turn ${next} new guests`) + ".click()")
      await wait(`!document.querySelector(".modal-card") && document.body.innerText.includes("New guests turned ${next}.")`)
    }
    assert.ok(await evaluate(guests + '.getAttribute("aria-label") === "New guests" && !!document.getElementById(' + guests + '.getAttribute("aria-describedby"))'))
    assert.ok(await evaluate(`[...document.querySelectorAll('tbody input[role=switch], th button, button[aria-pressed], input[type=search]')]
      .filter(e => e.offsetWidth).every(e => e.offsetWidth >= 44 && e.offsetHeight >= 44)`))
    await search("Contoso")
    await click("tbody button[aria-haspopup=dialog]")
    await wait('document.querySelector("dialog[open] code")')
    assert.equal(await evaluate('document.querySelector("dialog[open] code").textContent'),
      "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000001/adminconsent?client_id=00000000-0000-0000-0000-000000000005")
    assert.ok(await evaluate(`document.querySelector('dialog [aria-label^="Copy consent link"]') !== null`))
    await click("dialog[open] header button")
    await wait('!document.querySelector("dialog[open]")')
    await click("tbody input[role=switch]")
    await wait('document.querySelector(".modal-card")')
    assert.ok(await evaluate('!document.querySelector("dialog[open] article")'))
  }
  await resize(690)
  for (const [mode, theme] of [["ready", "light"], ["ready", "dark"], ["stale", "dark"], ["save-failed", "light"]]) {
    await visit("customer-sign-in/guests?customerId=cust-1&mode=" + mode)
    await evaluate(`document.querySelector('.appearance-option input[value="${theme}"]').click()`)
    await wait(`document.documentElement.dataset.theme === "${theme}"`)
    await wait('document.querySelectorAll("tbody tr").length === 3')
    await click("tbody button[aria-haspopup=dialog]")
    for (const action of mode === "ready" ? ["Suspend guest", "Reinstate guest"] : ["Suspend guest"]) {
      await wait(button(action))
      await evaluate(`{ const b = ${button(action)}; b.focus(); b.click() }`)
      await wait('document.querySelector(".modal-card")')
      assert.ok(await evaluate('document.querySelector(".modal-card").innerText.includes("Entra")'))
      assert.ok(await evaluate('document.documentElement.scrollWidth <= document.documentElement.clientWidth && [...document.querySelectorAll(".modal-card,.modal-footer,.modal-content")].every(e => e.scrollWidth <= e.clientWidth + 1)'))
      assert.ok(await evaluate('document.querySelector(".modal-card").innerText.includes("guest-000")'))
      await click(".modal-footer button:last-child")
      await wait('!document.querySelector(".modal-card") && document.querySelector("dialog[open] .notice-banner")')
      await wait('document.activeElement?.innerText === "' + (mode === "save-failed" || action === "Reinstate guest" ? "Suspend guest" : "Reinstate guest") + '"')
      const expected = mode === "stale" ? "Guest access changed" : mode === "save-failed" ? "Could not confirm" :
        action === "Suspend guest" ? "Guest suspended." : "Guest reinstated."
      assert.ok(await evaluate(`document.querySelector("dialog[open]").innerText.includes("${expected}")`))
      assert.equal(await evaluate('document.querySelectorAll("tbody tr").length'), 3)
    }
  }
  // A refused change is an alert, and the focus never gets lost behind the closed dialog.
  await visit("customer-sign-in?mode=stale")
  await wait('document.querySelector("label input[role=switch]")')
  await evaluate('document.querySelector("label input[role=switch]").focus()')
  await click("label input[role=switch]")
  await wait(button("Turn on new guests"))
  await evaluate(`{ const b = ${button("Turn on new guests")}; b.click(); b.click() }`)
  await wait('!document.querySelector(".modal-card") && document.querySelector(".notice-banner-error[role=alert]")')
  assert.ok(await evaluate('document.activeElement !== document.body && !document.querySelector("label input[role=switch]").checked'))
  await visit("customer-sign-in?mode=empty")
  await wait('document.body.innerText.includes("3 guests of 1 customer still sign in through your directory")')
  await visit("customer-sign-in?mode=paused")
  await wait('document.querySelector("label input[role=switch]:disabled")')
  await wait('document.querySelectorAll("tbody tr").length === 2')
  assert.ok(await evaluate('!document.body.innerText.includes("still sign in through your directory")'), "Paused guests cannot sign in")
  for (const page of ["general", "customer-modules"]) {
    await visit(page)
    const toggle = 'document.querySelector("input[role=switch]")'
    const checked = await evaluate(toggle + ".checked")
    await evaluate(toggle + ".click()")
    await wait(`!${button("Cancel")}.disabled`)
    assert.ok(await evaluate(`!${button("Discard changes")}`))
    await evaluate(button("Cancel") + ".click()")
    await wait(toggle + ".checked === " + checked)
  }
  await visit("client-secrets")
  assert.ok(await evaluate('!document.body.innerText.includes("guide, part 3")'))
  await visit("notifications")
  await wait('document.querySelector("article")')
  assert.ok(await evaluate('getComputedStyle(document.querySelector("article")).borderLeftWidth === "0px"'))
  for (const page of ["platform-updates", "api-access", "admin-billing?tab=usage"]) {
    await visit(page)
    await wait('document.body.innerText.includes("Vienna time")')
  }
  await visit("backups")
  assert.ok(await evaluate(`(() => {
    const field = document.querySelector("[name=time]")
    field.value = "23:59"
    const valid = field.checkValidity()
    field.value = "24:00"
    return valid && !field.checkValidity() && !document.body.innerText.includes("INSTALL.md")
  })()`))
  await visit("platform-certificate?state=failed")
  assert.ok(await evaluate('document.querySelector(".state-icon.is-attention") && !document.body.innerText.includes("RESTORE_FAILED")'))
  await visit("customer-billing")
  assert.ok(await evaluate('document.body.innerText.includes("Vienna time · Price list")'))
}
