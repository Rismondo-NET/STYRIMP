import assert from "node:assert/strict"
import { writeFileSync } from "node:fs"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"
import { join } from "node:path"
import { setTimeout as delay } from "node:timers/promises"

export async function checkRegistration({ evaluate, wait, send, visit, resize, scheme }) {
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
  await click("Keep details")
  await wait(group + '.value === "preview-field"')
  await evaluate(`(() => {
    const data = new DataTransfer()
    data.items.add(new File(["Hardware Hash\\nAAA="], "devices.csv"))
    ${first}.dispatchEvent(new DragEvent("drop", { bubbles: true, dataTransfer: data }))
  })()`)
  await click("Undo import")
  const escape = () => send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
  const question = `document.querySelector('dialog[role="alertdialog"][open]')`
  const unload = () => evaluate('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
  const ask = async () => {
    await wait(question)
    assert.equal(await evaluate(question + '.querySelector("h3").textContent'), "Discard the device details?")
    assert.equal(await evaluate("document.activeElement.textContent"), "Keep editing")
  }
  const keep = async () => {
    await ask()
    await click("Keep editing")
    await wait("!" + question)
  }
  const discard = async () => {
    await ask()
    await click("Discard details")
    await wait('!document.querySelector(".modal-card")')
    assert.ok(await unload())
  }
  const switchCustomer = async () => {
    await evaluate('document.querySelector(".customer-switcher-trigger").click()')
    const other = `document.querySelector('.customer-switcher-option[aria-selected="false"]')`
    await wait(other)
    await evaluate(other + ".click()")
  }
  await evaluate(first + ".focus()")
  await escape()
  await ask()
  await escape()
  await wait("!" + question + " && document.activeElement === " + first)
  await wait(first + '.value === "EX-0003"')
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    await evaluate(`document.documentElement.dataset.theme = "${theme}"`)
    for (const width of [390, 690]) {
      await resize(width)
      await evaluate('document.querySelector(".modal-close").click()')
      await ask()
      assert.ok(await evaluate(`[${question}, document.documentElement].every(el => el.scrollWidth <= el.clientWidth + 1) &&
        ${question}.scrollHeight <= ${question}.clientHeight && getComputedStyle(${question}).color !== getComputedStyle(${question}).backgroundColor`))
      await click("Keep editing")
      await wait("document.activeElement === " + first)
    }
  }
  await resize(1440)
  for (const type of ["mousePressed", "mouseReleased"])
    await send("Input.dispatchMouseEvent", { type, x: 3, y: 3, button: "left", clickCount: 1 })
  await keep()
  const overview = `document.querySelector('.portal-nav-link[href*="admin-overview"]')`
  await evaluate(overview + ".click()")
  await keep()
  await switchCustomer()
  await keep()
  assert.ok(await evaluate(first + '.value === "EX-0003" && !location.search.includes("customerId=")'))
  await switchCustomer()
  await discard()
  await wait('location.search.includes("customerId=")')
  await click("Register devices")
  await wait(first + '.value === ""')
  assert.ok(await unload())
  await paste(sample)
  const current = await evaluate("location.href")
  await evaluate("history.back()")
  await keep()
  assert.equal(await evaluate("location.href"), current)
  await evaluate("history.back()")
  await discard()
  await wait('!location.search.includes("customerId=")')
  await click("Register devices")
  await wait(first + '.value === ""')
  await click("Close registration")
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
  await click("Close registration")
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
  await click("Close registration")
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
  await click("Close registration")
  await discard()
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
  assert.ok(await unload(), "acceptance releases the guard")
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
  await click("I checked both · unlock form")
  await wait('document.querySelector(".modal-card").innerText.includes("Could not refresh all")')
  assert.ok(await evaluate(register + ".disabled"))
  await evaluate(register + ".click()")
  await click("I checked both · unlock form")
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
      await click("Close registration")
      await keep()
      assert.ok(await evaluate(button("Register 2 devices") + ".disabled"))
      await click("I checked both · unlock form")
      await wait(button("Register 2 devices") + " && !" + button("Register 2 devices") + ".disabled")
    }
    await choose("preview-field")
    await click("Start empty")
    await click("Close registration")
  }

  const runCommand = async () => {
    await send("Input.dispatchKeyEvent", { type: "keyDown", key: "k", code: "KeyK", modifiers: 2, windowsVirtualKeyCode: 75 })
    await wait('document.querySelector(".command-dialog[open]")')
    await evaluate('[...document.querySelectorAll(".command-result")].find(el => el.querySelector(".command-result-label")?.textContent === "Overview").click()')
  }
  await start("accepted")
  await paste(sample)
  await runCommand()
  await keep()
  await runCommand()
  await discard()
  await wait('location.pathname.endsWith("/admin-overview")')

  await start("accepted")
  await paste(sample)
  await evaluate(overview + ".click()")
  await ask()
  await click("Discard details")
  await wait('location.pathname.endsWith("/admin-overview")')

  for (const end of [
    'document.querySelector(".portal-signout-button").click()',
    'history.replaceState(null, "", "?state=other-staff")',
  ]) {
    await start("accepted")
    await paste(sample)
    await wait(first + '.value === "EX-0001"')
    await escape()
    await ask()
    await evaluate(end)
    await wait('!document.querySelector(".modal-card, dialog[role=alertdialog][open]")')
    assert.ok(await unload())
  }

  // The sign-in dialog offers to copy the details first, so they must stay.
  await start("accepted")
  await paste(sample)
  await wait(first + '.value === "EX-0001"')
  await evaluate('window.dispatchEvent(new Event("styrimp:sign-in-ended"))')
  await delay(100)
  assert.equal(await evaluate(first + ".value"), "EX-0001")

  // A file can still be reading when the user leaves. Its late answer cannot fill a new editor.
  await start("accepted")
  await evaluate(String.raw`(() => {
    const data = new DataTransfer()
    const file = new File(["Hardware Hash\nAAA="], "devices.csv")
    file.arrayBuffer = () => new Promise(resolve => { window.finishRead = () => resolve(new TextEncoder().encode("Hardware Hash\nAAA=").buffer) })
    data.items.add(file)
    const input = document.querySelector('.modal-card input[type="file"]')
    input.files = data.files
    input.dispatchEvent(new Event("change", { bubbles: true }))
  })()`)
  await wait(button("Reading file…"))
  await escape()
  await discard()
  await click("Register devices")
  await wait(first)
  await evaluate("window.finishRead()")
  assert.equal(await evaluate(first + ".value"), "")
  assert.ok(await unload())
  await click("Close registration")

  await start("held")
  await switchCustomer()
  await wait('location.search.includes("customerId=") && !document.querySelector(".modal-card")')
  await click("Register devices")
  await wait(first)
  await choose("preview-office")
  await paste(sample)
  await evaluate('window.submissions = 0; window.addEventListener("preview-registration-sent", () => window.submissions++)')
  await click("Register 2 devices")
  await wait('document.body.innerText.includes("Sending registration")')
  await escape()
  await evaluate(overview + ".click()")
  await evaluate("history.back()")
  await delay(150)
  assert.ok(await evaluate('location.search.includes("customerId=") && document.querySelector(".command-trigger").disabled && document.querySelector(".customer-switcher-trigger").disabled'))
  assert.ok(!await evaluate(question))
  assert.equal(await unload(), false)
  await evaluate('window.dispatchEvent(new Event("preview-registration-accept"))')
  await wait(button("Open Operations"))
  assert.equal(await evaluate("window.submissions"), 1)
  await click("Done")
  assert.ok(await unload())
  await click("Register devices")
  await wait(first)
  await choose("preview-office")
  await paste(sample)
  await click("Register 2 devices")
  await wait("window.submissions === 2")
  await evaluate('document.querySelector(".portal-signout-button").click()')
  await wait('!document.querySelector(".modal-card")')
  assert.ok(await unload())
  await evaluate('window.dispatchEvent(new Event("preview-registration-accept"))')
  await click("Register devices")
  await wait(first)
  assert.equal(await evaluate(first + ".value"), "")
  assert.equal(await evaluate("window.submissions"), 2)
  await click("Close registration")
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async newTab => {
    let prompts = 0
    const tab = await newTab(event => {
      if (event === "Page.javascriptDialogOpening") {
        prompts++
        void tab.send("Page.handleJavaScriptDialog", { accept: false })
      }
    })
    await tab.send("Page.enable")
    await checkRegistration(tab)
    assert.equal(prompts, 0, "discard never asks twice")
    await tab.visit("admin-devices")
    await tab.wait('[...document.querySelectorAll("button")].some(b => b.textContent.trim() === "Register devices" && !b.disabled)')
    await tab.evaluate('[...document.querySelectorAll("button")].find(b => b.textContent.trim() === "Register devices").click()')
    await tab.wait('document.querySelector("textarea")')
    await tab.evaluate('document.querySelector("textarea").focus()')
    await tab.send("Input.dispatchKeyEvent", { type: "keyDown", key: "a", code: "KeyA", text: "a", windowsVirtualKeyCode: 65 })
    await tab.wait('document.querySelector("textarea").value === "a"')
    for (const action of ["Page.reload", "Page.close"]) {
      const expected = prompts + 1
      await tab.send(action)
      for (let i = 0; i < 50 && prompts < expected; i++) await delay(20)
      assert.equal(prompts, expected, action)
      await tab.wait('document.querySelector("textarea")?.value === "a"')
    }
  })
  console.log("Registration checks passed in Chrome")
}
