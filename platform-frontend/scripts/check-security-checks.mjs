import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

// Runs in a tab of the console check. Run on its own: node scripts/check-security-checks.mjs
export async function checkSecurityChecks({ visit, resize, scheme, wait, evaluate, send }) {
  const rows = 'document.querySelectorAll("tbody tr")'
  const first = 'document.querySelector("tbody button[aria-haspopup=dialog]")'
  const dialog = 'document.querySelector("dialog[open]")'
  const key = async (key, windowsVirtualKeyCode) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, code: key, windowsVirtualKeyCode, text: key === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [390, 690, 1440]) {
      await resize(width)
      await visit("security-checks")
      await wait(rows + ".length === 11")
      assert.ok(await evaluate("document.documentElement.scrollWidth <= innerWidth"))
      assert.equal(await evaluate('getComputedStyle(document.querySelector("tbody td")).fontSize'), "14px")
      assert.ok(await evaluate('document.querySelector("h1").innerText === "Security checks"'))
      assert.match(await evaluate('document.querySelector(\'[aria-label="Result"]\').innerText'), /Action needed\s*3\s*Not known\s*2\s*Passed\s*6/i)
      await evaluate(first + ".focus()")
      await key("Enter", 13)
      await wait(dialog + '?.innerText.includes("Next step")')
      assert.ok(await evaluate(dialog + '.querySelector("a").href.includes("/preview/access-requests")'))
      assert.ok(await evaluate(dialog + ".scrollWidth <= " + dialog + ".clientWidth + 1"))
      await key("Escape", 27)
      await wait("!" + dialog + " && document.activeElement === " + first)
      await evaluate('document.querySelector(\'[aria-label="Result"] button:last-child\').click()')
      await wait(rows + ".length === 6")
      await evaluate('document.querySelector(\'input[placeholder="Search checks"]\').focus()')
      await send("Input.insertText", { text: "mail" })
      await wait(rows + ".length === 1")
      assert.match(await evaluate(first + ".innerText"), /Mail encryption/)
    }
  }
  console.log("Checked security checks")
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkSecurityChecks(await open()) })
}
