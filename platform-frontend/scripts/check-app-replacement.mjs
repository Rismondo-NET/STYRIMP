import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

// Runs in a tab of the console check. Run on its own: node scripts/check-app-replacement.mjs
export async function checkAppReplacement({ evaluate, wait, send, visit, resize, scheme }) {
  const button = name => `[...document.querySelectorAll(".modal-card button")].find(b => b.innerText === "${name}" && !b.disabled)`
  const key = async () => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: type === "keyDown" ? "\r" : "" })
  }
  async function press(selector) {
    await wait(selector)
    // The dialog moves the focus to its heading in the next frame. Let that happen first.
    await evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(true))))")
    await evaluate(selector + ".focus()")
    await key()
  }
  const fits = async () => assert.ok(await evaluate(`[document.documentElement, ...document.querySelectorAll(".modal-content,.modal-footer,.modal-card")]
    .every(e => e.scrollWidth <= e.clientWidth + 1)`))
  for (const theme of ["light", "dark"]) for (const width of [690, 390, 1440]) {
    await scheme(theme)
    await resize(width, 800)
    await visit("client-secrets?state=configured")
    await evaluate(`document.querySelector('.appearance-option input[value="${theme}"]').click()`)
    await wait(`document.documentElement.dataset.theme === "${theme}"`)
    assert.equal(await evaluate(`document.querySelectorAll('[aria-label^="Replace app for"]').length`), 3)
    for (const name of ["MSP", "Customer Portal", "Partner Center"]) {
      const action = verb => `document.querySelector('button[aria-label="${verb} for STYRIMP - ${name}"]')`
      await press(action("Replace app"))
      await wait('document.activeElement.name === "clientId"')
      await fits()
      const id = "00000000-0000-0000-0000-00000000000" + (name === "Customer Portal" ? 8 : 9)
      await evaluate(`document.querySelectorAll("#app-replacement input").forEach((el,i) => { el.value = ["${id}", "synthetic-preview", "01.01.2034"][i] })`)
      await press(button("Check app"))
      if (name === "MSP") {
        assert.equal(await evaluate("Boolean(" + button("Switch app") + ")"), false)
        await press(button("Start trial sign-in"))
        await wait('document.querySelector(".modal-content").innerText.includes("Trial passed")')
      }
      await wait(button("Switch app"))
      assert.ok(await evaluate(`document.querySelector(".modal-content").innerText.includes("${name === "MSP" ? "14 staff accounts" : name === "Customer Portal" ? "Approved people · 24" : "Customers · 12"}")`))
      assert.ok(await evaluate('!document.querySelector(".modal-card input[type=password]")'))
      await fits()
      await press(button("Switch app"))
      await wait('!document.querySelector(".modal-card")')
      await press(action("Manage replacement"))
      if (name !== "Partner Center") {
        await press(button("Review impact"))
        if (name === "MSP") await press(button("Start trial sign-in"))
        await press(button("Restore previous app"))
      } else {
        await press(button("Finish replacement"))
        await wait('document.querySelector(".modal-title").innerText === "Finish replacement"')
        await press(button("Finish replacement"))
      }
      await wait('!document.querySelector(".modal-card")')
      await wait(action("Replace app"))
      await fits()
    }
  }
  console.log("Checked app replacement")
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkAppReplacement(await open()) })
}
