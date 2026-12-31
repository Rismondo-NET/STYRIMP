import assert from "node:assert/strict"

export async function checkPortalSettings(tab) {
  const { resize, visit, evaluate, wait } = tab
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
  assert.ok(await evaluate(`!${button("Register devices")}`))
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
  assert.equal(await evaluate(`document.querySelector('[aria-label="Copy consent link"]').innerText`), "Copy consent link")
  await visit("customer?customerId=cust-1&state=replaced")
  await wait(switches + ".length === 1")
  await evaluate(switches + "[0].click()")
  await wait(button("Turn off sign-in"))
  await evaluate('window.dispatchEvent(new Event("offline"))')
  await evaluate('window.dispatchEvent(new Event("online"))')
  await wait('!document.querySelector(".modal-card") && document.body.innerText.includes("The setting changed. Check it again.")')
  await visit("customer?customerId=cust-1&state=reload-failed")
  await wait(switches + ".length === 1")
  await evaluate(switches + "[0].click()")
  await wait(button("Turn off sign-in"))
  await evaluate(button("Turn off sign-in") + ".click()")
  await wait('document.body.innerText.includes("Could not load customer access") && document.body.innerText.includes("Customer sign-in turned off")')
  await visit("customer?customerId=cust-1&state=missing")
  await wait('document.querySelector("input[aria-label^=\\"Customer sign-in for\\"]")?.disabled')
  await visit("customer?customerId=cust-1")
  await search("noah@")
  assert.ok(await evaluate('document.querySelector("tbody").innerText.includes("No access")'))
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
    assert.ok(await evaluate('document.body.innerText.includes("Former guest accounts")'))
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
  for (const width of [390, 690, 1440]) for (const theme of ["light", "dark"]) {
    await resize(width)
    await visit("customer-sign-in/former-guests?customerId=cust-1&mode=ready")
    await evaluate(`document.querySelector('.appearance-option input[value="${theme}"]').click()`)
    await wait(`document.documentElement.dataset.theme === "${theme}"`)
    await wait('document.querySelectorAll("tbody tr").length === 3')
    await click("tbody button[aria-haspopup=dialog]")
    await wait('document.querySelector("dialog[open]")?.innerText.includes("Next step")')
    assert.ok(await evaluate('document.documentElement.scrollWidth <= document.documentElement.clientWidth'))
    assert.ok(await evaluate('!document.querySelector("dialog[open] button.ui-button-destructive")'))
  }
  await resize(690)
  await visit("customer-sign-in?mode=empty")
  await wait('document.querySelector("tbody tr")')
  assert.ok(await evaluate('!document.body.innerText.includes("Former guest accounts")'))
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
  await checkLicenseReminders(tab)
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

export async function checkLicenseReminders({ resize, visit, evaluate, wait, scheme, send }) {
  const toggle = 'document.querySelectorAll(\'[aria-labelledby="reminder-heading"] [role=switch]\')'
  const sample = 'document.querySelector(\'select:has(option[value="license"])\')'
  const button = name => `[...document.querySelectorAll('dialog[open] button')].find(b => b.textContent.startsWith("${name}"))`
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    await visit("notifications")
    // The console check runs this in a tab whose storage is blocked. Then no theme was saved either.
    await evaluate('try { localStorage.removeItem("styrimp-theme") } catch {} document.documentElement.removeAttribute("data-theme")')
    assert.equal(await evaluate(toggle + ".length"), 2)
    assert.ok(await evaluate(`[...${toggle}].every(t => !t.checked)`))
    await evaluate(toggle + "[0].focus()")
    await send("Input.dispatchKeyEvent", { type: "keyDown", key: " ", code: "Space", windowsVirtualKeyCode: 32 })
    await send("Input.dispatchKeyEvent", { type: "keyUp", key: " ", code: "Space", windowsVirtualKeyCode: 32 })
    await wait(toggle + "[0].checked")
    await evaluate(`${sample}.value = "license"; ${sample}.dispatchEvent(new Event("change", { bubbles: true }))`)
    await wait('document.querySelector("iframe")?.srcdoc.includes("Renews with 12 seats")')
    for (const width of [1440, 690, 390]) {
      await resize(width)
      assert.ok(await evaluate("document.documentElement.scrollWidth <= innerWidth"))
    }
    // The switch is an unsaved change, so the browser would ask before the next page. Put it back.
    const free = () => evaluate('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
    assert.equal(await free(), false)
    await evaluate(toggle + "[0].click()")
    await wait('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
    await visit("admin-licenses?customerId=cust-1&tab=subscriptions&renewal=60")
    const row = '[...document.querySelectorAll("tbody tr")].find(r => r.innerText.includes("Business Premium"))'
    await wait(row)
    await evaluate(row + '.querySelector("[aria-haspopup=dialog]").click()')
    await wait(button("Dismiss deadline"))
    await evaluate(button("Dismiss deadline") + ".click()")
    await wait(button("Restore deadline"))
    for (const width of [390, 690, 1440]) {
      await resize(width)
      assert.ok(await evaluate('document.querySelector("dialog[open] article").scrollWidth <= document.querySelector("dialog[open] article").clientWidth'))
    }
    await evaluate(button("Restore deadline") + ".click()")
    await wait('document.querySelector("dialog[open]")?.innerText.includes("Deadline restored for all staff.")')
    await evaluate('document.querySelector("dialog[open] button[aria-label=Close]").click()')
    await visit("admin-licenses?customerId=cust-1&tab=subscriptions&renewal=60&state=reminder-refused")
    await wait(row)
    await evaluate(row + '.querySelector("[aria-haspopup=dialog]").click()')
    await wait(button("Dismiss deadline"))
    await evaluate(button("Dismiss deadline") + ".click()")
    await wait('document.querySelector("dialog[open] [role=alert]")?.innerText.includes("This reminder has changed")')
    assert.ok(await evaluate("Boolean(" + button("Dismiss deadline") + ")"), "a refused change must keep the deadline visible")
    await evaluate('document.querySelector("dialog[open] button[aria-label=Close]").click()')
  }
}
