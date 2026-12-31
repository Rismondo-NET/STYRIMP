// Real mouse and touch input against the overlay fixtures: a click on the backdrop closes an overlay
// only when press and click both land there, and never loses typed input or a running save.
import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { setTimeout as delay } from "node:timers/promises"
import { withPreview } from "./console-browser.mjs"

export async function checkBackdrop({ visit, resize, evaluate, wait, send, scheme }) {
  // The fixture page has no shell, so it is opened from a page that has one.
  const show = async () => {
    mark = 0
    await visit("admin-overview")
    await evaluate('window.previousPage = true; location.href = "/preview/overlays"')
    await wait('!window.previousPage && document.readyState === "complete" && document.querySelector("#open-details")')
  }
  const wake = () => evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))")
  const rect = selector => evaluate(`(() => { const r = document.querySelector('${selector}').getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom } })()`)
  const centre = async selector => { const r = await rect(selector); return [(r.left + r.right) / 2, (r.top + r.bottom) / 2] }
  const mouse = (type, x, y) => send("Input.dispatchMouseEvent", { type, x, y, button: type === "mouseMoved" ? "none" : "left", buttons: type === "mouseReleased" ? 0 : 1, clickCount: type === "mouseMoved" ? 0 : 1 })
  const press = async (x, y) => { await mouse("mouseMoved", x, y); await mouse("mousePressed", x, y) }
  const release = async (x, y) => { await mouse("mouseMoved", x, y); await mouse("mouseReleased", x, y); await wake() }
  const click = async (x, y) => { await press(x, y); await release(x, y) }
  const drag = async ([x, y], [toX, toY]) => {
    await press(x, y)
    for (let i = 1; i <= 5; i++) await mouse("mouseMoved", x + (toX - x) * i / 5, y + (toY - y) * i / 5)
    await release(toX, toY)
  }
  const touch = (type, x, y) => send("Input.dispatchTouchEvent", { type, touchPoints: type === "touchEnd" || type === "touchCancel" ? [] : [{ x, y, id: 1 }] })
  const tap = async (x, y) => { await touch("touchStart", x, y); await touch("touchEnd", x, y); await delay(60); await wake() }
  const swipe = async ([x, y], [toX, toY], cancel = false) => {
    await touch("touchStart", x, y)
    for (let i = 1; i <= 5; i++) await touch("touchMove", x + (toX - x) * i / 5, y + (toY - y) * i / 5)
    await touch(cancel ? "touchCancel" : "touchEnd", toX, toY)
    await delay(60)
    await wake()
  }
  // Entries since the page opened, ignoring the clicks the check itself makes on the fixture.
  let mark = 0
  const log = async () => (await evaluate('document.querySelector("#log").textContent')).split(" | ").filter(Boolean).slice(mark).join(" | ")
  const forget = async () => { mark = (await evaluate('document.querySelector("#log").textContent')).split(" | ").filter(Boolean).length }
  const opener = async id => { await evaluate(`document.querySelector("#${id}").focus()`); const [x, y] = await centre("#" + id); await click(x, y) }
  const open = async (id, ready) => { await opener(id); await wait(ready); await wake() }
  const overlay = kind => kind === "drawer" ? 'document.querySelector("dialog[open]:not(.modal-card)")' : 'document.querySelector(".modal-backdrop")'
  const isOpen = async kind => evaluate(`Boolean(${overlay(kind)})`)
  const closeAll = async () => {
    for (let i = 0; i < 4; i++) {
      if (!await evaluate('Boolean(document.querySelector("dialog[open], .modal-backdrop"))')) return
      await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
      await delay(100)
    }
  }
  // A point that no overlay covers and that is not inside a panel.
  const outsideOfDrawer = async () => { const r = await rect("dialog[open]"); return r.left > 24 ? [r.left / 2, r.top + 300] : null }
  const outsideOfModal = async () => [3, 3]
  const panelOfModal = ".modal-backdrop .modal-card"

  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [1440, 390]) {
      const where = `${theme} ${width}px: `
      await resize(width, 900)
      await show()
      await evaluate("document.fonts.ready.then(() => true)")
      await wake()

      // --- Drawer with details only
      await evaluate(`document.querySelector("#list").scrollTop = 120; document.querySelector('input[aria-label="Select row 5"]').click()`)
      await open("open-details", 'document.querySelector("dialog[open] h2")')
      const box = await rect("dialog[open]")
      // Inside padding, the keyboard and a drag that crosses the edge never close it.
      await click(box.left + 2, box.bottom - 2)
      await click(box.left + 1, box.top + 400)
      assert.ok(await isOpen("drawer"), where + "padding click keeps the drawer")
      await evaluate("document.querySelector('dialog[open]').click()")
      await wake()
      assert.ok(await isOpen("drawer"), where + "keyboard-made click keeps the drawer")
      const out = await outsideOfDrawer()
      if (out) {
        await drag([box.left + 30, 300], out)
        assert.ok(await isOpen("drawer"), where + "drag from inside to outside keeps the drawer")
        await drag(out, [box.left + 30, 300])
        assert.ok(await isOpen("drawer"), where + "drag from outside to inside keeps the drawer")
        // A click on the backdrop over a row, a button and a link closes only the drawer.
        const target = await evaluate(`(() => { const b = document.querySelector("#list p:nth-child(9) button").getBoundingClientRect(); return [b.left + b.width / 2, b.top + b.height / 2] })()`)
        assert.ok(target[0] < box.left, where + "a row button lies under the backdrop")
        await forget()
        const scrollBefore = await evaluate('document.querySelector("#list").scrollTop')
        await click(...target)
        await wait("!" + overlay("drawer"))
        assert.equal(await log(), "closed details", where + "nothing beneath was clicked: " + await log())
        assert.ok(await evaluate('document.activeElement === document.querySelector("#open-details")'), where + "focus returns to the opener")
        assert.equal(await evaluate('document.querySelector("#list").scrollTop'), scrollBefore, where + "scroll position is kept")
        assert.ok(await evaluate('document.querySelector(\'input[aria-label="Select row 5"]\').checked'), where + "selection is kept")
        // Selected text behind the drawer survives a backdrop click.
        await open("open-details", 'document.querySelector("dialog[open] h2")')
        await evaluate(`(() => { const t = document.querySelector("#list p:nth-child(12) label"); getSelection().selectAllChildren(t) })()`)
        await click(...target)
        await wait("!" + overlay("drawer"))
        assert.ok((await evaluate("getSelection().toString()")).includes("Example row 12"), where + "text selection is kept")
        // Another close path: Escape and Close behave as before.
        await open("open-details", 'document.querySelector("dialog[open] h2")')
        await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
        await wait("!" + overlay("drawer"))
      } else {
        await closeAll()
      }
      await open("open-details", 'document.querySelector("dialog[open] h2")')
      await evaluate('[...document.querySelectorAll("dialog[open] footer button")].find(b => b.innerText === "Close").click()')
      await wait("!" + overlay("drawer"))
      await wait('document.activeElement === document.querySelector("#open-details")')

      // --- Nested: a dialog opened from a drawer closes alone
      await open("open-details", 'document.querySelector("dialog[open] h2")')
      await forget()
      await opener("nested-modal")
      await wait('document.querySelector(".modal-backdrop")')
      await wake()
      assert.ok(await evaluate('getComputedStyle(document.querySelector(".modal-card")).backgroundColor !== "rgba(0, 0, 0, 0)"'), where + "modal is drawn")
      await click(...await outsideOfModal())
      await wait('!document.querySelector(".modal-backdrop")')
      assert.ok(await isOpen("drawer"), where + "the drawer stays when its modal is dismissed")
      assert.equal(await log(), "closed modal", where + "only the modal closed")
      assert.ok(await evaluate('document.activeElement === document.querySelector("#nested-modal")'), where + "focus returns into the drawer")
      await opener("nested-dialog")
      await wait('document.querySelectorAll("dialog[open]").length === 2')
      await wake()
      const inner = await rect("dialog[open] dialog[open]")
      await click(inner.left - 1 < 0 ? 0.5 : (inner.left - 1) / 2 || 0.5, 5)
      assert.equal(await evaluate('document.querySelectorAll("dialog[open]").length'), 2, where + "a confirmation never closes by backdrop")
      await evaluate('[...document.querySelectorAll("dialog[open] dialog[open] button")].find(b => b.innerText === "Cancel").click()')
      await wait('document.querySelectorAll("dialog[open]").length === 1')
      assert.ok(await isOpen("drawer"), where + "the drawer stays when its confirmation closes")
      await closeAll()
      await wait('!document.querySelector("dialog[open]")')

      // --- Drawer with typed input
      await open("open-form", 'document.querySelector("#field")')
      const form = await outsideOfDrawer()
      if (form) {
        await click(...form)
        await wait("!" + overlay("drawer"))
        await wait('document.activeElement === document.querySelector("#open-form")')
        await open("open-form", 'document.querySelector("#field")')
      }
      await evaluate('document.querySelector("#field").focus()')
      await send("Input.insertText", { text: "Example Name" })
      await wait('document.querySelector("#field").value === "Example Name"')
      if (form) {
        await click(...form)
        assert.ok(await isOpen("drawer"), where + "changed input keeps the drawer open")
        assert.ok(await evaluate('document.activeElement === document.querySelector("dialog[open]")'), where + "focus moves to the panel")
        assert.equal(await evaluate('document.querySelector("#field").value'), "Example Name", where + "input is kept")
      }
      await closeAll()

      // --- Drawer while saving
      await open("open-busy", 'document.querySelector("dialog[open] h2")')
      const busy = await outsideOfDrawer()
      if (busy) {
        await click(...busy)
        assert.ok(await isOpen("drawer"), where + "a running save is never interrupted")
      }
      await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
      await delay(100)
      assert.ok(await isOpen("drawer"), where + "Escape ignores a running save")
      await evaluate('document.querySelector("dialog[open]").requestClose?.()')
      await show()
      await wake()

      // --- Modal
      await forget()
      await open("open-plain", 'document.querySelector("#plain-field")')
      const card = await rect(panelOfModal)
      // Inner padding, and a press inside released on the backdrop, keep it open.
      await click(card.left + 2, card.top + 2)
      assert.ok(await isOpen("modal"), where + "modal padding keeps it open")
      await drag([card.left + 30, card.top + 30], await outsideOfModal())
      assert.ok(await isOpen("modal"), where + "drag from inside to the backdrop keeps the modal")
      await drag(await outsideOfModal(), [card.left + 30, card.top + 30])
      assert.ok(await isOpen("modal"), where + "drag from the backdrop to the inside keeps the modal")
      await evaluate('document.querySelector(".modal-backdrop").click()')
      await wake()
      assert.ok(await isOpen("modal"), where + "keyboard-made click keeps the modal")
      await click(...await outsideOfModal())
      await wait('!document.querySelector(".modal-backdrop")')
      await wait('document.activeElement === document.querySelector("#open-plain")')
      assert.equal(await log(), "closed plain")
      await open("open-plain", 'document.querySelector("#plain-field")')
      await evaluate('document.querySelector("#plain-field").focus()')
      await send("Input.insertText", { text: "Example" })
      await click(...await outsideOfModal())
      assert.ok(await isOpen("modal"), where + "changed input keeps the modal")
      assert.ok(await evaluate('document.activeElement === document.querySelector(".modal-card")'), where + "focus moves to the modal panel")
      await closeAll()
    }
  }

  // --- Safari gives a pressed button no focus. The overlay still returns to it.
  await scheme("light")
  await resize(1440, 900)
  await show()
  for (const [id, ready] of [["open-details", 'document.querySelector("dialog[open] h2")'], ["open-plain", 'document.querySelector("#plain-field")']]) {
    await evaluate(`document.querySelector("#${id}").addEventListener("mousedown", event => event.preventDefault())`)
    await evaluate("document.activeElement.blur()")
    const [x, y] = await centre("#" + id)
    await press(x, y)
    assert.ok(await evaluate("document.activeElement === document.body"), id + " takes no focus when pressed")
    await release(x, y)
    await wait(ready)
    await closeAll()
    await wait('!document.querySelector("dialog[open], .modal-backdrop")')
    await wait(`document.activeElement === document.querySelector("#${id}")`)
  }

  // --- The real pages use the same behaviour
  await scheme("light")
  await resize(1440, 900)
  const named = (name, inside = "") => `[...document.querySelectorAll("${inside}button")].find(b => b.innerText.startsWith("${name}") || b.getAttribute("aria-label") === "${name}")`
  const backdropPoint = async () => { const r = await rect("dialog[open]"); return [r.left / 2, r.top + 200] }
  const change = (selector, value) => evaluate(`(() => {
    const field = document.querySelector('${selector}')
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field), "value").set.call(field, "${value}")
    field.dispatchEvent(new Event(field.tagName === "SELECT" ? "change" : "input", { bubbles: true }))
  })()`)
  // Subscriptions: a row opens the details, a backdrop click returns to the same row.
  await visit("admin-licenses?tab=subscriptions&state=inventory")
  await wait('document.querySelectorAll("tbody tr").length === 50')
  await evaluate('document.querySelectorAll("tbody tr")[20].scrollIntoView({ block: "center" })')
  const top = await evaluate("scrollY")
  const rowCell = await evaluate(`(() => { const r = document.querySelectorAll("tbody tr")[20].cells[2].getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2] })()`)
  await click(...rowCell)
  await wait('document.querySelector("dialog[open] h2")')
  await click(...await backdropPoint())
  await wait("!document.querySelector('dialog[open]')")
  await wait('document.activeElement === document.querySelectorAll("tbody tr")[20].querySelector("[aria-haspopup=dialog]")')
  assert.equal(await evaluate("scrollY"), top, "subscriptions: scroll position is kept")
  assert.equal(await evaluate('document.querySelectorAll("tbody tr").length'), 50, "subscriptions: loaded rows are kept")
  // Edit columns: a changed layout stays open, an unchanged one closes.
  await evaluate("scrollTo(0, 0)")
  await evaluate(named("Columns") + ".focus(); " + named("Columns") + ".click()")
  await wait('document.querySelector("dialog[open] h2")?.innerText === "Edit columns"')
  await click(...await backdropPoint())
  await wait("!document.querySelector('dialog[open]')")
  await wait("document.activeElement === " + named("Columns"))
  await evaluate(named("Columns") + ".focus(); " + named("Columns") + ".click()")
  await wait('document.querySelector("dialog[open] h2")?.innerText === "Edit columns"')
  await change('select[aria-label="Add column"]', await evaluate('document.querySelector(\'select[aria-label="Add column"] option:not([disabled])\').value'))
  await click(...await backdropPoint())
  assert.ok(await evaluate('Boolean(document.querySelector("dialog[open] h2")?.innerText === "Edit columns" && document.activeElement === document.querySelector("dialog[open]"))'), "columns: a changed layout keeps the editor open")
  await evaluate(named("Cancel", "dialog[open] ") + ".click()")
  await wait("!document.querySelector('dialog[open]')")

  // Access recovery: the help modal only shows details, the review drawer holds a tick box.
  await visit("../preview/access-recovery?scene=unmatched".replace("../preview/", ""))
  await wait(named("How to check"))
  await evaluate(named("How to check") + ".focus(); " + named("How to check") + ".click()")
  await wait('document.querySelector(".modal-backdrop")')
  await click(...await outsideOfModal())
  await wait("!document.querySelector('.modal-backdrop')")
  await wait("document.activeElement === " + named("How to check"))
  await evaluate(named("Review Sample Workshop") + ".focus(); " + named("Review Sample Workshop") + ".click()")
  await wait('document.querySelector("dialog[open]")?.innerText.includes("May request changes")')
  await click(...await backdropPoint())
  await wait("!document.querySelector('dialog[open]')")
  await evaluate(named("Review Sample Workshop") + ".focus(); " + named("Review Sample Workshop") + ".click()")
  await wait('document.querySelector("dialog[open] input[type=checkbox]")')
  await evaluate('document.querySelector("dialog[open] input[type=checkbox]").click()')
  await click(...await backdropPoint())
  assert.ok(await evaluate('Boolean(document.querySelector("dialog[open] input:checked"))'), "access recovery: a ticked review keeps the drawer open")
  await closeAll()

  // Credentials: an empty form closes, typed input stays, the token is never closed by a backdrop click.
  await visit("api-access")
  await wait(named("Create credential"))
  await evaluate(named("Create credential") + ".focus(); " + named("Create credential") + ".click()")
  await wait('document.querySelector(".modal-backdrop")')
  await click(...await outsideOfModal())
  await wait("!document.querySelector('.modal-backdrop')")
  await wait("document.activeElement === " + named("Create credential"))
  await evaluate(named("Create credential") + ".focus(); " + named("Create credential") + ".click()")
  await wait('document.querySelector(".modal-backdrop input:not([type=checkbox]):not([type=search])")')
  await evaluate('document.querySelector(".modal-backdrop input:not([type=checkbox]):not([type=search])").focus()')
  await send("Input.insertText", { text: "Example" })
  await click(...await outsideOfModal())
  assert.ok(await isOpen("modal"), "credentials: typed input keeps the form open")
  await closeAll()
  // The real one-time secret display and a revoke confirmation never close by backdrop.
  await evaluate(named("Create credential") + ".focus(); " + named("Create credential") + ".click()")
  await wait('document.querySelector(".modal-backdrop input:not([type=checkbox]):not([type=search])")')
  await evaluate('document.querySelector(".modal-backdrop input:not([type=checkbox]):not([type=search])").focus()')
  await send("Input.insertText", { text: "Example service" })
  await evaluate('document.querySelector(".modal-backdrop input[type=checkbox]").click(); [...document.querySelectorAll(".modal-backdrop input[type=radio]")].find(r => r.parentElement.innerText.includes("All customers")).click()')
  await evaluate('document.querySelector(".modal-footer button[type=submit]").click()')
  await wait('document.querySelector(".modal-title")?.innerText === "Save credential"')
  await click(...await outsideOfModal())
  assert.equal(await evaluate('document.querySelector(".modal-title")?.innerText'), "Save credential", "credentials: the one-time secret never closes by backdrop")
  await closeAll()
  await evaluate(named("Revoke VERNIMP") + ".focus(); " + named("Revoke VERNIMP") + ".click()")
  await wait('document.querySelector(".modal-backdrop")')
  await click(...await outsideOfModal())
  assert.ok(await isOpen("modal"), "credentials: a confirmation never closes by backdrop")
  await closeAll()

  // Orders: a pending request opens the details, a backdrop click returns to its row.
  await visit("admin-orders")
  await wait('document.querySelectorAll("tbody tr").length > 0')
  await evaluate(`(() => { const row = [...document.querySelectorAll("tbody tr")].find(r => r.innerText.includes("Waiting for approval")); window.pendingRow = row; row.querySelector("[aria-haspopup=dialog]").click() })()`)
  await wait('document.querySelector("dialog[open]")?.innerText.includes("Requested by")')
  await click(...await backdropPoint())
  await wait("!document.querySelector('dialog[open]')")
  await wait('document.activeElement === window.pendingRow.querySelector("[aria-haspopup=dialog]")')

  // Access requests: a chosen decision is something to lose, a finished one is not.
  await visit("access-requests")
  await wait('document.querySelectorAll("tbody tr").length > 0')
  await evaluate('document.querySelector("tbody [aria-haspopup=dialog]").focus(); document.querySelector("tbody [aria-haspopup=dialog]").click()')
  await wait('document.querySelector("dialog[open] h2")')
  await wait(named("Reject", "dialog[open] "))
  await evaluate(named("Reject", "dialog[open] ") + ".click()")
  await wait(named("Confirm", "dialog[open] "))
  await click(...await backdropPoint())
  assert.ok(await evaluate("Boolean(document.querySelector('dialog[open]'))"), "access requests: a chosen decision keeps the drawer open")
  await evaluate(named("Cancel", "dialog[open] ") + ".click()")
  await click(...await backdropPoint())
  await wait("!document.querySelector('dialog[open]')")

  // Billing access saves at once, so the drawer closes again after a finished save.
  await visit("customers?state=inventory")
  await wait('document.querySelectorAll("tbody tr").length > 0')
  await evaluate('document.querySelector("tbody [aria-haspopup=dialog]").focus(); document.querySelector("tbody [aria-haspopup=dialog]").click()')
  await wait('document.querySelector("dialog[open] [role=switch]")')
  await evaluate('document.querySelector("dialog[open] [role=switch]").click()')
  await wait('document.querySelector("dialog[open]")?.innerText.includes("Billing access saved")')
  await click(...await backdropPoint())
  await wait("!document.querySelector('dialog[open]')")

  // A CSV dropped on the upload dialog fires no input event, and is still unsaved input.
  await visit("admin-devices")
  await wait(named("Register devices") + " && !" + named("Register devices") + ".disabled")
  await evaluate(named("Register devices") + ".focus(); " + named("Register devices") + ".click()")
  await wait('document.querySelector("#add-device-group")')
  await evaluate(`(() => {
    const group = document.querySelector("#add-device-group")
    group.selectedIndex = [...group.options].findIndex(option => option.value && option.value !== group.value)
    for (const type of ["input", "change"]) group.dispatchEvent(new Event(type, { bubbles: true }))
  })()`)
  await click(...await outsideOfModal())
  // A chosen group alone is no device detail, so nothing is lost and nothing is asked.
  await wait("!document.querySelector('dialog[open], .modal-backdrop')")
  await evaluate(named("Register devices") + ".click()")
  await wait('document.querySelector("#add-device-group")')
  await evaluate(`(() => {
    const data = new DataTransfer()
    data.items.add(new File(["Serial Number,Manufacturer,Model\\nEXAMPLE1,Example,Model"], "example.csv", { type: "text/csv" }))
    document.querySelector("#add-device-group").dispatchEvent(new DragEvent("drop", { dataTransfer: data, bubbles: true, cancelable: true }))
  })()`)
  await wait('document.querySelector("textarea")?.value === "EXAMPLE1"')
  await click(...await outsideOfModal())
  await wait('document.querySelector("dialog[role=alertdialog][open]")')
  assert.ok(await isOpen("modal"), "upload: a dropped file keeps the dialog open")
  await evaluate(named("Keep editing") + ".click()")
  await wait('!document.querySelector("dialog[role=alertdialog][open]")')
  assert.equal(await evaluate('document.querySelector("textarea").value'), "EXAMPLE1")
  await evaluate(`(() => {
    const group = document.querySelector("#add-device-group")
    group.value = "preview-office"
    group.dispatchEvent(new Event("change", { bubbles: true }))
  })()`)
  await wait(named("Start empty"))
  await evaluate(named("Start empty") + ".click()")
  await closeAll()

  // Alerts panel, search and mobile menu share the rule.
  await visit("admin-overview")
  await wait('document.querySelector("[aria-controls][aria-haspopup=dialog].topbar-button")')
  const bell = 'document.querySelector(".topbar-button[aria-haspopup=dialog]")'
  await evaluate(`${bell}.focus(); ${bell}.click()`)
  await wait('document.querySelector(".attention-panel[open]")')
  await wake()
  const panel = await rect(".attention-panel[open]")
  await drag([panel.left + 40, 300], [panel.left / 2, 300])
  assert.ok(await evaluate('Boolean(document.querySelector(".attention-panel[open]"))'), "alerts: a drag from the panel to the backdrop keeps it open")
  await click(panel.left + 2, panel.bottom - 2)
  assert.ok(await evaluate('Boolean(document.querySelector(".attention-panel[open]"))'), "alerts: a click on the panel padding keeps it open")
  await click(panel.left / 2, 300)
  await wait('!document.querySelector(".attention-panel[open]")')
  await wait(`document.activeElement === ${bell}`)
  await evaluate('document.querySelector(".command-trigger").focus(); document.querySelector(".command-trigger").click()')
  await wait('document.querySelector(".command-dialog[open]")')
  await wake()
  const palette = await rect(".command-dialog[open]")
  await send("Input.insertText", { text: "over" })
  await drag([palette.left + 80, palette.top + 30], [palette.left - 60, palette.top + 30])
  assert.ok(await evaluate('Boolean(document.querySelector(".command-dialog[open]"))'), "search: selecting text out of the field keeps it open")
  await click(palette.left - 30, palette.top + 100)
  await wait('!document.querySelector(".command-dialog[open]")')
  await wait('document.activeElement === document.querySelector(".command-trigger")')
  await resize(390, 900)
  await evaluate('document.querySelector(".portal-menu-toggle").focus(); document.querySelector(".portal-menu-toggle").click()')
  await wait('document.querySelector(".portal-drawer[open]")')
  await wake()
  const menu = await rect(".portal-drawer[open]")
  await click(menu.left + 2, menu.top + 2)
  assert.ok(await evaluate('Boolean(document.querySelector(".portal-drawer[open]"))'), "menu: a click on the padding keeps it open")
  await evaluate('document.querySelector(".portal-drawer").click()')
  assert.ok(await evaluate('Boolean(document.querySelector(".portal-drawer[open]"))'), "menu: a keyboard-made click keeps it open")
  await evaluate('document.querySelector(".portal-drawer .portal-menu-toggle").click()')
  await wait('!document.querySelector(".portal-drawer[open]")')
  await resize(1440, 900)

  // --- Touch: a tap closes, a scroll or a cancelled touch does not
  await scheme("light")
  await send("Emulation.setTouchEmulationEnabled", { enabled: true, maxTouchPoints: 1 })
  try {
    for (const width of [600, 390]) {
      const where = `touch ${width}px: `
      await resize(width, 900)
      await show()
      await wake()
      if (width === 600) {
        await open("open-details", 'document.querySelector("dialog[open] h2")')
        const out = await outsideOfDrawer()
        assert.ok(out, where + "the drawer leaves a backdrop")
        await tap(...out)
        assert.ok(!await isOpen("drawer") || await (async () => { await wait("!" + overlay("drawer")); return true })(), where + "a tap on the backdrop closes the drawer")
        await open("open-details", 'document.querySelector("dialog[open] h2")')
        await swipe(out, [out[0], out[1] + 60])
        assert.ok(await isOpen("drawer"), where + "a scroll that starts on the backdrop keeps the drawer")
        await swipe(out, [out[0], out[1]], true)
        assert.ok(await isOpen("drawer"), where + "a cancelled touch keeps the drawer")
        const box = await rect("dialog[open]")
        await tap(box.left + 2, box.bottom - 2)
        assert.ok(await isOpen("drawer"), where + "a tap on the padding keeps the drawer")
        await swipe([box.left + 40, 300], out)
        assert.ok(await isOpen("drawer"), where + "a swipe from the panel to the backdrop keeps the drawer")
        await forget()
        await tap(...out)
        await wait("!" + overlay("drawer"))
        assert.equal(await log(), "closed details")
        await wait('document.activeElement === document.querySelector("#open-details")')
      }
      await open("open-plain", 'document.querySelector("#plain-field")')
      const card = await rect(panelOfModal)
      await tap(card.left + 2, card.top + 2)
      assert.ok(await isOpen("modal"), where + "a tap on modal padding keeps it open")
      await swipe([3, 3], [3, 80])
      assert.ok(await isOpen("modal"), where + "a scroll that starts on the modal backdrop keeps it open")
      await tap(3, 3)
      await wait('!document.querySelector(".modal-backdrop")')
      await wait('document.activeElement === document.querySelector("#open-plain")')
    }
  } finally {
    await send("Emulation.setTouchEmulationEnabled", { enabled: false })
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async newTab => { await checkBackdrop(await newTab()); console.log("Backdrop checks passed in Chrome") })
}
