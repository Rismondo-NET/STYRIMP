import assert from "node:assert/strict"
import { writeFileSync } from "node:fs"
import { join } from "node:path"
import { setTimeout as delay } from "node:timers/promises"

function driver({ evaluate, wait, visit }) {
  const button = name => `[...document.querySelectorAll("button")].find(b => b.textContent.trim() === ${JSON.stringify(name)})`
  async function click(name) {
    await wait(button(name) + " && !" + button(name) + ".disabled")
    await evaluate(button(name) + ".click()")
  }
  const group = 'document.querySelector("#add-device-group")'
  const first = 'document.querySelector("textarea")'
  const choose = id => evaluate(`${group}.value = "${id}"; ${group}.dispatchEvent(new Event("change", { bubbles: true }))`)
  async function start(state, audience = "admin") {
    await visit(audience + "-devices?state=" + state)
    await click("Register devices")
    await wait(first)
  }
  const paste = text => evaluate(`(() => {
    const data = new DataTransfer()
    data.setData("text/plain", ${JSON.stringify(text)})
    ${first}.dispatchEvent(new ClipboardEvent("paste", { bubbles: true, cancelable: true, clipboardData: data }))
  })()`)
  const sample = "EX-0001\tFabrikam\tAtlas 14\nEX-0002\tFabrikam\tAtlas 14"
  return { button, click, group, first, choose, start, paste, sample }
}

export async function checkRegistration(tab, newTab) {
  const { evaluate, wait, send, visit, resize, scheme } = tab
  const { button, click, group, first, choose, start, paste, sample } = driver({ evaluate, wait, visit })
  async function capture(name) {
    const dir = process.env.REGISTRATION_SCREENSHOTS
    if (!dir) return
    for (const theme of ["light", "dark"]) {
      await scheme(theme)
      await evaluate(`document.documentElement.dataset.theme = "${theme}"`)
      for (const width of [1440, 690, 390]) {
        await resize(width)
        await delay(180)
        assert.ok(await evaluate('[document.documentElement,...document.querySelectorAll(".modal-card,.modal-content")].every(el => el.scrollWidth <= el.clientWidth + 1)'), name + " overflow at " + width)
        assert.ok(await evaluate(`[...document.querySelectorAll(".modal-card [aria-label='Device rows'], .modal-card [data-index] button")].every(el => el.scrollHeight <= el.clientHeight + 1)`), name + " nested scroll at " + width)
        const { data } = await send("Page.captureScreenshot")
        writeFileSync(join(dir, name + "-" + theme + "-" + width + ".png"), Buffer.from(data, "base64"))
      }
    }
    await resize(1440)
  }
  await resize(1440)
  await start("accepted")
  assert.equal(await evaluate(group + ".value"), "")
  await choose("preview-office")
  await paste(sample)
  await wait(button("Register 2 devices"))
  await capture("modal")
  await evaluate(first + ".focus()")
  await evaluate('[...document.querySelectorAll(".modal-card button")].find(b => b.textContent.trim() === "Expand").click()')
  await wait(button("Modal"))
  assert.ok(await evaluate("document.activeElement === " + first))
  await capture("workspace")
  await click("Modal")
  await click("Undo paste")
  await paste(Array.from({ length: 5000 }, (_, i) => "EX-" + i + "\tFabrikam\tAtlas").join("\n"))
  await wait(button("Register 5000 devices"))
  assert.ok(await evaluate('document.querySelectorAll("textarea").length < 100'))
  await evaluate(`document.querySelector(".modal-content").scrollTop = 1000000`)
  await wait(`document.querySelector('[aria-label="Serial number 5000"]')`)
  assert.equal(await evaluate(`document.querySelector('[aria-label="Serial number 5000"]').value`), "EX-4999")
  await evaluate('[...document.querySelectorAll(".modal-card button")].find(b => b.textContent.trim() === "Expand").click()')
  await wait(button("Modal"))
  await wait(`document.querySelector('[aria-label="Serial number 5000"]')`)
  await click("Modal")
  await click("Undo paste")
  await wait(first + '.value === ""')
  await paste("EX-0003\tFabrikam\tAtlas 14")
  await wait(first + '.value === "EX-0003"')
  await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 })
  await wait('document.activeElement?.ariaLabel === "Serial number 2"')
  assert.equal(await evaluate('document.querySelector("[data-index=\\"1\\"] [data-field=manufacturer]").value'), "Fabrikam")
  await send("Input.insertText", { text: "EX-0004" })
  await wait(button("Register 2 devices"))
  await choose("preview-field")
  await click("Move draft")
  await wait(group + '.value === "preview-field"')
  await evaluate(`(() => {
    const data = new DataTransfer()
    data.items.add(new File(["Hardware Hash\\nAAA="], "devices.csv"))
    ${first}.dispatchEvent(new DragEvent("drop", { bubbles: true, dataTransfer: data }))
  })()`)
  await click("Undo import")
  await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
  await click("Resume draft · Field devices")
  await wait(first + '.value === "EX-0003"')
  await click("Close draft")
  const customer = 'document.querySelector(".customer-switcher-name").textContent'
  const drafted = await evaluate(customer)
  await evaluate('document.querySelector(".customer-switcher-trigger").click()')
  await wait('document.querySelector(\'.customer-switcher-option[aria-selected="false"]\')')
  await evaluate('document.querySelector(\'.customer-switcher-option[aria-selected="false"]\').click()')
  await wait('location.search.includes("customerId=")')
  await click("Register devices")
  await wait(first + '.value === ""')
  await click("Close draft")
  // The draft waited for its own customer. It is discarded here, so the next page load has nothing to warn about.
  await evaluate('document.querySelector(".customer-switcher-trigger").click()')
  const option = `[...document.querySelectorAll(".customer-switcher-option")].find(o => o.querySelector("strong")?.textContent === ${JSON.stringify(drafted)})`
  await wait(option)
  await evaluate(option + ".click()")
  await click("Resume draft · Field devices")
  await wait(first + '.value === "EX-0003"')
  await choose("preview-office")
  await click("Start empty")
  await wait(first + '.value === ""')
  await click("Close draft")
  await visit("admin-devices?tab=groups")
  await wait(button("Add devices"))
  const tabs = 'document.querySelectorAll("[role=tab]")'
  assert.ok(await evaluate(`[...${tabs}].every(tab => document.getElementById(tab.getAttribute("aria-controls"))?.getAttribute("aria-labelledby") === tab.id)`), "every tab has its panel")
  await evaluate('document.querySelector("[role=tab][aria-selected=true]").focus()')
  await send("Input.dispatchKeyEvent", { type: "keyDown", key: "ArrowLeft", code: "ArrowLeft", windowsVirtualKeyCode: 37 })
  await wait('document.activeElement.id === "autopilot-tab-devices" && document.activeElement.ariaSelected === "true"')
  await send("Input.dispatchKeyEvent", { type: "keyDown", key: "ArrowRight", code: "ArrowRight", windowsVirtualKeyCode: 39 })
  await wait('document.activeElement.id === "autopilot-tab-groups"')
  await capture("groups")
  await click("Add devices")
  await wait(group + '.value === "preview-field"')
  await click("Close draft")
  await click("Create device group")
  await wait(group + '.value === "//new"')
  await evaluate('document.querySelector(".modal-content input:not([type])").focus()')
  await send("Input.insertText", { text: "Workshop laptops" })
  await paste(sample)
  await wait(button("Create group and register 2 devices"))
  await capture("new-group")
  await click("Clear list")
  await click("Clear rows")
  await click("Undo clear")
  await wait(button("Create group and register 2 devices"))
  assert.equal(await evaluate('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))'), false)
  await choose("preview-office")
  await click("Start empty")
  await click("Close draft")
  await start("accepted")
  await evaluate(`(() => {
    const data = new DataTransfer()
    data.items.add(new File(["Device Serial Number,Windows Product ID,Hardware Hash\\nEX-0009,,AAA="], "devices.csv"))
    ${first}.dispatchEvent(new DragEvent("drop", { bubbles: true, dataTransfer: data }))
  })()`)
  const hash = 'document.querySelector("[data-field=hardwareHash]")'
  const serial = 'document.querySelector("[data-field=serialNumber]")'
  await wait(hash + ' && ' + serial + '?.value === "EX-0009"')
  await evaluate(hash + ".focus()")
  for (const text of ["B", "C"]) await send("Input.insertText", { text })
  await wait("!" + serial)
  await click("Undo edit")
  await wait(serial + '?.value === "EX-0009" && ' + hash + '.value === "AAA="')
  // A draft would ask before the next page opens.
  await choose("preview-office")
  await click("Start empty")
  await click("Close draft")
  await start("no-groups")
  await choose("//new")
  await wait('document.querySelector(".modal-content input:not([type])")')
  await evaluate('document.querySelector(".modal-content input:not([type])").focus()')
  await send("Input.insertText", { text: "Workshop laptops" })
  await paste(sample)
  await click("Create group and register 2 devices")
  await click("Done")
  await start("one-group", "customer")
  assert.equal(await evaluate(group + ".value"), "preview-office")
  await paste(sample)
  await wait(button("Register 2 devices"))
  await evaluate(`(() => {
    window.submissions = 0
    const original = FormData.prototype.set
    FormData.prototype.set = function (...args) {
      if (args[0] === "file") window.submissions++
      return original.apply(this, args)
    }
    const submit = ${button("Register 2 devices")}
    submit.click()
    submit.click()
  })()`)
  await wait(button("Open Operations"))
  assert.equal(await evaluate("window.submissions"), 1)
  await capture("result")
  await click("Open Operations")
  await wait('document.querySelector("#autopilot-tab-operations")?.ariaSelected === "true"')
  await start("registration-review")
  await choose("preview-office")
  await paste(sample)
  for (const reason of ["No change was sent", "Sign in again", "too large", "Registration refused", "Too many requests"]) {
    await click("Register 2 devices")
    await wait(`document.querySelector(".modal-card").innerText.includes("${reason}")`)
    assert.equal(await evaluate(first + ".value"), "EX-0001")
  }
  const register = button("Register 2 devices")
  assert.ok(await evaluate(register + ".disabled"))
  await click("Register 2 devices")
  await wait('document.querySelector(".modal-card").innerText.includes("outcome unknown")')
  await evaluate(register + ".click()")
  await click("I checked both · unlock draft")
  await wait('document.querySelector(".modal-card").innerText.includes("Could not refresh all")')
  assert.ok(await evaluate(register + ".disabled"))
  await evaluate(register + ".click()")
  await click("I checked both · unlock draft")
  await click("Register 2 devices")
  await wait('document.querySelector(".modal-card").innerText.includes("Check finished")')
  await click("Done")
  await visit("admin-devices?state=writes-off")
  await wait('document.body.innerText.includes("turned off")')
  assert.ok(await evaluate("!" + button("Register devices")))
  for (const state of ["row-errors", "unconfirmed"]) {
    await start(state)
    await choose("preview-office")
    await paste(sample)
    await click("Register 2 devices")
    if (state === "row-errors") {
      await wait('document.querySelectorAll(\'textarea[aria-invalid="true"]\').length === 2')
      await capture(state)
    } else {
      await wait('document.body.innerText.includes("outcome unknown")')
      await capture("unknown")
      await click("Close draft")
      await click("Resume draft · Office laptops")
      await wait(first)
      assert.ok(await evaluate(button("Register 2 devices") + ".disabled"))
      await click("I checked both · unlock draft")
      await wait(button("Register 2 devices") + " && !" + button("Register 2 devices") + ".disabled")
    }
    await choose("preview-field")
    await click("Start empty")
    await click("Close draft")
  }
  await checkRegistrationSessions(tab, newTab)
}

export async function checkRegistrationSessions(tab, newTab, { signOuts = 1 } = {}) {
  const { evaluate, wait, visit, resize } = tab
  const { button, click, first, choose, paste, sample } = driver(tab)

  // A request in progress belongs to the draft: an editor opened again can neither unlock nor send it a second time.
  await resize(1440)
  const name = 'document.querySelector(".customer-switcher-name").textContent'
  const switchTo = async customer => {
    await evaluate('document.querySelector(".customer-switcher-trigger").click()')
    const option = `[...document.querySelectorAll(".customer-switcher-option")].find(o => o.getAttribute("aria-selected") === "false"${customer ? ` && o.querySelector("strong")?.textContent === ${JSON.stringify(customer)}` : ""})`
    await wait(option)
    await evaluate(option + ".click()")
    if (customer) await wait(name + ` === ${JSON.stringify(customer)}`)
  }
  const answer = () => evaluate('window.dispatchEvent(new Event("styrimp:preview-answer"))')
  const sends = () => evaluate("window.submissions")
  const unloads = () => evaluate('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
  const hold = async () => {
    await visit("admin-devices?state=held")
    const own = await evaluate(name)
    // Two entries in the history of this document, so that Back and Forward keep it.
    await switchTo()
    await wait(name + ` !== ${JSON.stringify(own)}`)
    await switchTo(own)
    await click("Register devices")
    await wait(first)
    await choose("preview-office")
    await paste(sample)
    await wait(button("Register 2 devices") + " && !" + button("Register 2 devices") + ".disabled")
    await evaluate(`(() => {
      window.submissions = 0
      const original = FormData.prototype.set
      FormData.prototype.set = function (...args) {
        if (args[0] === "file") window.submissions++
        return original.apply(this, args)
      }
    })()`)
    await click("Register 2 devices")
    await wait(button("Sending…"))
    return own
  }
  const move = async (direction, own) => {
    await evaluate(`history.${direction}()`)
    await wait(name + (direction === "back" ? " !== " : " === ") + JSON.stringify(own) + ' && !document.querySelector(".modal-card")')
  }
  let own = await hold()
  await move("back", own)
  await move("forward", own)
  await click("Resume draft · Office laptops")
  await wait(button("Sending…"))
  assert.ok(await evaluate(button("Sending…") + ".disabled && document.querySelector(\"#add-device-group\").matches(\":disabled\")"))
  assert.ok(!await evaluate(button("I checked both · unlock draft") + " || " + button("Register 2 devices")), "nothing to unlock or send again")
  await evaluate(button("Sending…") + ".click()")
  assert.equal(await sends(), 1)
  await answer()
  await wait(button("Open Operations"))
  assert.equal(await sends(), 1)
  await click("Done")
  await wait('!' + button("Resume draft · Office laptops"))
  assert.equal(await unloads(), true)

  // The answer arrives while another customer is shown.
  own = await hold()
  await move("back", own)
  await answer()
  assert.ok(!await evaluate('document.querySelector(".modal-card")'), "another customer learns nothing")
  await evaluate("history.forward()")
  await wait(name + ` === ${JSON.stringify(own)} && ` + button("Open Operations"))
  await click("Done")

  const signOut = () => evaluate('document.querySelector(".portal-signout-button").click()')
  const resume = button("Resume draft · Office laptops")
  const emptyEditor = async () => {
    await click("Register devices")
    await wait(first + '.value === ""')
    assert.ok(!await evaluate(button("Open Operations") + " || " + button("I checked both · unlock draft") + " || " + button("Sending…")))
    await click("Close draft")
  }

  for (let run = 0; run < signOuts; run++) {
    // Sign-out drops the draft also when the page stays, as after a cancelled unload warning. The late answer changes nothing.
    own = await hold()
    await move("back", own)
    await move("forward", own)
    assert.equal(await unloads(), false)
    await signOut()
    await wait("!" + resume)
    assert.equal(await unloads(), true)
    await answer()
    await emptyEditor()
  }

  // Without an answer in time the outcome is unknown. A late answer still counts while the draft is locked.
  const limit = 6 * 60_000
  own = await hold()
  await move("back", own)
  await evaluate(`(() => {
    const real = window.setTimeout.bind(window)
    window.setTimeout = (run, ms, ...rest) => ms === ${limit} ? (window.expire = run, 0) : real(run, ms, ...rest)
  })()`)
  // The clock has to be in place before the request starts.
  await evaluate("history.forward()")
  await wait(name + ` === ${JSON.stringify(own)}`)
  await click("Resume draft · Office laptops")
  await answer()
  await click("Done")
  await click("Register devices")
  await choose("preview-office")
  await paste(sample)
  await click("Register 2 devices")
  await wait(button("Sending…"))
  await evaluate("window.expire()")
  await wait(button("I checked both · unlock draft"))
  assert.ok(await evaluate(`!(${button("Sending…")}) && ${button("Register 2 devices")}.disabled`), "locked, not sent again")
  assert.equal(await sends(), 2)
  await answer()
  await wait(button("Open Operations"))
  assert.equal(await sends(), 2)
  await click("Done")

  // An ended sign-in hides the draft until the server names the same person again.
  own = await hold()
  await answer()
  await click("Done")
  await click("Register devices")
  await choose("preview-office")
  await paste(sample)
  await click("Close draft")
  await evaluate('window.dispatchEvent(new Event("styrimp:sign-in-ended"))')
  await wait("!" + resume)
  await wait('document.querySelector(".session-ended[open]")?.innerText.includes("Your unsent device registration is hidden.")')
  await evaluate('document.querySelector(".session-ended").close()')
  await evaluate(`(() => {
    const real = window.fetch.bind(window)
    window.fetch = (input, init) => input === "/api/me" ? Promise.resolve(Response.json({ userId: window.me })) : real(input, init)
    window.me = "user-preview-admin"
    window.dispatchEvent(new Event("focus"))
  })()`)
  await click("Resume draft · Office laptops")
  await wait(first + '.value === "EX-0001"')
  await choose("preview-field")
  await click("Start empty")
  await click("Close draft")

  // Signing out in another tab drops this tab's draft and request.
  if (!newTab) return
  const other = await newTab()
  await other.visit("admin-devices")
  for (const pending of [false, true]) {
    await tab.send("Page.bringToFront")
    own = await hold()
    if (!pending) {
      await answer()
      await click("Done")
      await click("Register devices")
      await choose("preview-office")
      await paste(sample)
      await click("Close draft")
      await wait(resume)
    }
    assert.equal(await unloads(), false)
    await other.send("Page.bringToFront")
    await other.evaluate('document.querySelector(".portal-signout-button").click()')
    await tab.send("Page.bringToFront")
    await wait(`!(${resume}) && !document.querySelector(".modal-card")`)
    assert.equal(await unloads(), true)
    if (pending) await answer()
    await emptyEditor()
  }
}
