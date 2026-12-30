import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

export async function checkManifestPrivacy(newTab) {
  const events = []
  const { visit, wait, send, evaluate } = await newTab(method => {
    if (/^(Network.requestWillBeSent|Runtime.consoleAPICalled|Runtime.exceptionThrown|DOMStorage\.domStorageItems?)/.test(method))
      events.push(method)
  })
  await visit("client-secrets?state=configured")
  for (const domain of ["Network", "Runtime", "DOMStorage"]) await send(domain + ".enable")
  const snapshot = () => evaluate("JSON.stringify([location.href, document.cookie, localStorage, sessionStorage])")
  const before = await snapshot()
  const open = 'document.querySelector("button[aria-label^=\'Check manifest for\']").click()'
  await evaluate(open)
  await wait('document.activeElement.matches("textarea")')
  events.length = 0
  for (const file of [false, true]) {
    await evaluate(`(() => {
      const transfer = new DataTransfer()
      const json = JSON.stringify({ appId: "00000000-0000-0000-0000-000000000002",
        displayName: "<img src=/manifest-test>", passwordCredentials: [{ secretText: "private-marker" }] })
      if (${file}) {
        const input = document.querySelector('.modal-content input[type=file]')
        transfer.items.add(new File([json], "app.json"))
        input.files = transfer.files
        input.dispatchEvent(new Event("change", { bubbles: true }))
      } else {
        transfer.setData("text/plain", json)
        document.activeElement.dispatchEvent(new ClipboardEvent("paste", { clipboardData: transfer, bubbles: true, cancelable: true }))
      }
    })()`)
    await wait('document.querySelector(".modal-content").innerText.includes("Possible secret detected")')
    assert.ok(await evaluate('!document.body.innerHTML.includes("private-marker") && !document.querySelector(".modal-content img") && !document.querySelector("textarea").value'))
    await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape" })
    await wait('!document.querySelector(".modal-content")')
    await evaluate(open)
    await wait('document.activeElement.matches("textarea")')
    assert.ok(await evaluate('!document.querySelector(".modal-content").innerText.includes("Possible secret detected")'))
  }
  assert.equal(await snapshot(), before)
  assert.deepEqual(events, [], "Manifest input must stay local and silent")
}

/** Both dialogs of all three apps: 1040 px beside a step list, full screen up to 800 px, nothing wider than its box, every focused control visible. */
export async function checkRegistrationDialogs({ evaluate, wait, send, visit, resize, scheme }) {
  const press = async (selector, key = "Enter") => {
    if (selector) await evaluate(`${selector}.focus()`)
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, code: key, windowsVirtualKeyCode: { Enter: 13, Escape: 27, Tab: 9 }[key], ...(type === "keyDown" && key === "Enter" ? { text: "\r" } : {}) })
  }
  const box = expected => evaluate(`(() => {
    const card = document.querySelector(".modal-card").getBoundingClientRect(), footer = document.querySelector(".modal-footer").getBoundingClientRect()
    const wide = [...document.querySelectorAll(".modal-card, .modal-card *")].some(e => e.clientWidth && getComputedStyle(e).display !== "inline" && e.scrollWidth > e.clientWidth + 1)
    return !wide && (innerHeight <= 420 || footer.bottom <= innerHeight + 1) && ${expected}
  })()`)
  const headings = () => evaluate('[...document.querySelectorAll(".modal-content h4")].filter(e => e.getClientRects().length).length')
  // The middle of the focused control must be on top, not under a bar or outside the scrolled part.
  const seen = `(() => { const e = document.activeElement, r = e.getBoundingClientRect(), x = r.x + r.width / 2, y = r.y + r.height / 2, top = document.elementFromPoint(x, y)
    return Boolean(e.closest(".modal-card") && top && (e.contains(top) || top.contains(e) && !top.matches(".modal-card, .modal-content, .modal-backdrop"))) })()`
  async function tabThrough(where) {
    const stops = await evaluate('[...document.querySelectorAll(".modal-card :is(button, a[href], input, textarea, summary)")].filter(e => e.getClientRects().length).length')
    for (let i = 0; i <= stops; i++) {
      await press("", "Tab")
      assert.ok(await evaluate(seen), where + await evaluate('"hidden focus on " + (document.activeElement.getAttribute("aria-label") ?? (document.activeElement.innerText || document.activeElement.type))'))
    }
  }
  for (const [theme, width, height] of [["light", 1440, 900], ["dark", 1000, 640], ["light", 1440, 639], ["dark", 690, 900], ["light", 390, 844], ["dark", 320, 180]]) {
    const large = width > 800 && height >= 640, where = `${theme} ${width}x${height}: `
    const expected = large ? `card.width === Math.min(1040, innerWidth - 48) && card.height <= innerHeight * .85 + 1` : "card.width === innerWidth && card.height === innerHeight"
    await scheme(theme)
    await resize(width, height)
    await visit("client-secrets?state=configured")
    await evaluate(`document.querySelector('.appearance-option input[value="${theme}"]').click()`)
    await wait(`document.documentElement.dataset.theme === "${theme}"`)
    for (const app of ["MSP", "Customer Portal", "Partner Center"]) {
      const open = `document.querySelector('button[aria-label="Show setup for STYRIMP - ${app}"]')`
      await press(open)
      await wait('document.querySelector(".modal-card nav")')
      assert.ok(await box(expected), where + app + " setup fits")
      const steps = await evaluate('document.querySelectorAll(".modal-card nav button").length')
      assert.equal(steps, app === "Partner Center" ? 3 : 6)
      assert.equal(await headings(), large ? 1 : steps, where + "one step beside the list, or all below each other")
      if (app === "MSP") await tabThrough(where + "setup, ")
      if (app !== "Partner Center" && (width === 390 || width === 690)) {
        assert.match(await evaluate('document.querySelector(".modal-content").innerText'), /existing or shared app would drop its other settings/)
        const input = 'document.querySelector(".modal-content .field-label input")'
        const copy = '[...document.querySelectorAll(".modal-content button")].filter(e => e.innerText.startsWith("Copy manifest"))'
        await press(copy + "[0]")
        await wait('document.querySelector(".modal-content [role=alert]")?.innerText.includes("GUID")')
        assert.ok(await evaluate(input + '.getAttribute("aria-describedby").split(" ").every(id => document.getElementById(id))'))
        assert.equal(await evaluate(input + '.getAttribute("aria-invalid")'), "true")
        await evaluate(input + ".focus()")
        await send("Input.insertText", { text: "00000000-0000-0000-0000-000000000004" })
        await press(copy + "[0]")
        await wait('document.querySelector(".modal-content [role=alert]")?.innerText.includes("Partner Center already uses this app")')
        await evaluate(input + ".select()")
        await send("Input.insertText", { text: "11111111-1111-4111-8111-111111111111" })
        await evaluate('Object.defineProperty(navigator, "clipboard", {configurable: true, value: {writeText: async text => { window.block = JSON.parse(text) }}})')
        await press(copy + "[0]")
        await wait('window.block?.appId === "11111111-1111-4111-8111-111111111111"')
        assert.equal(await evaluate('window.block.requiredResourceAccess === undefined'), true)
        await press(copy + "[1]")
        await wait('window.block.requiredResourceAccess?.length === 2')
        assert.ok(await evaluate('window.block.optionalClaims.accessToken.some(claim => claim.name === "acct")'))
        await evaluate('delete window.block; delete navigator.clipboard')
        assert.ok(await box(expected), where + app + " copied manifest fits")
      }
      if (large) {
        await press('[...document.querySelectorAll(".modal-card nav button")].at(-1)')
        await wait(`document.querySelector(".modal-card nav [aria-current=step]").innerText.startsWith("${steps}")`)
        assert.ok(await evaluate(seen), where + "the chosen step stays visible in the list")
        assert.ok(await evaluate(`(() => { const area = document.querySelector(".modal-content").getBoundingClientRect(), list = document.querySelector(".modal-card nav").getBoundingClientRect()
          const title = [...document.querySelectorAll(".modal-content h4")].find(e => e.getClientRects().length).getBoundingClientRect()
          return title.top >= area.top && title.bottom <= area.bottom && list.top >= area.top && list.bottom <= area.bottom })()`), where + "the list fits and the chosen step is in view")
        await press('document.querySelectorAll(".modal-card nav button")[1]')
        await wait('document.querySelector(".modal-card nav [aria-current=step]").innerText.startsWith("2")')
        assert.ok(await evaluate('document.activeElement.getAttribute("aria-current") === "step"'), where + "the list keeps the focus")
        await press('[...document.querySelectorAll(".modal-content section button")].find(e => e.innerText.startsWith("Next:") && e.getClientRects().length)')
        await wait('document.activeElement.matches("h4") && document.activeElement.innerText.startsWith("3")')
      }
      await press('[...document.querySelectorAll(".modal-footer button")].find(e => e.innerText === "Check manifest")')
      await wait('document.activeElement.matches(".modal-content textarea")')
      await evaluate(`(() => { const data = new DataTransfer(); data.setData("text/plain", '{"appId":"00000000-0000-0000-0000-000000000099","web":{"redirectUris":["http://old.example.test/a"]}}')
        document.activeElement.dispatchEvent(new ClipboardEvent("paste", { clipboardData: data, bubbles: true, cancelable: true })) })()`)
      await wait('document.querySelector(".modal-content [role=status] h4")')
      assert.ok(await box(expected), where + app + " check fits")
      assert.match(await evaluate('document.querySelector(".modal-content section[data-level] h4").innerText'), app === "Partner Center" ? /^Blocks access · / : /^Blocks sign-in · /)
      if (app === "MSP") {
        if (height > 500) await evaluate('document.querySelector(".modal-content textarea").style.height = "300px"')
        await tabThrough(where + "check, ")
      }
      await press("", "Escape")
      await wait('!document.querySelector(".modal-card")')
      assert.ok(await evaluate(`document.activeElement === ${open}`), where + "focus returns to the button")
    }
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkRegistrationDialogs(await open()) })
  console.log("Registration dialogs fit and work with the keyboard.")
}
