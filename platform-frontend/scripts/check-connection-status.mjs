import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

export async function checkConnectionStatus({ visit, resize, scheme, wait, evaluate, send }) {
  const rows = 'document.querySelectorAll("tbody tr")'
  const first = 'document.querySelector("tbody button[aria-haspopup=dialog]")'
  const dialog = 'document.querySelector("dialog[open]")'
  const refresh = 'document.querySelector(".portal-page-title button")'
  const key = async (key, windowsVirtualKeyCode) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", {
      type, key, code: key, windowsVirtualKeyCode, text: key === "Enter" && type === "keyDown" ? "\r" : "",
    })
  }
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [390, 690]) {
      await resize(width)
      await visit("connection-status")
      await wait(rows + ".length === 5")
      assert.ok(await evaluate("document.documentElement.scrollWidth <= innerWidth"))
      const list = await evaluate('Array.from(' + rows + ', row => row.innerText)')
      for (const [index, state] of ["Needs attention", "Not verified", "Waiting", "Working", "Off"].entries())
        assert.ok(list[index].includes(state), list[index])
      await evaluate(first + ".focus()")
      await key("Enter", 13)
      await wait(dialog + '?.innerText.includes("Next step")')
      assert.match(await evaluate(dialog + ".innerText"), /Example North[\s\S]*Example South/)
      assert.ok(await evaluate(dialog + '.querySelector("a").href.includes("/preview/customers")'))
      assert.ok(await evaluate(dialog + ".querySelector('article').scrollWidth <= " + dialog + ".clientWidth + 1"))
      await key("Escape", 27)
      await wait("!" + dialog + " && document.activeElement === " + first)
      await evaluate(refresh + ".click()")
      await wait('document.querySelector(".portal-page-title").innerText.includes("10:05")')
      await visit("connection-status?state=error")
      await wait('document.querySelector("main").innerText.includes("Could not read connection status")')
      assert.equal(await evaluate(rows + ".length"), 0)
      await evaluate(refresh + ".click()")
      await wait(rows + ".length === 5")
      assert.ok(await evaluate('!document.querySelector("main").innerText.includes("Could not read connection status")'))
    }
  }
  console.log("Checked connection status")
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkConnectionStatus(await open()) })
}
