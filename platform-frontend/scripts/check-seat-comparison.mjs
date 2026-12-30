import assert from "node:assert/strict"
import { writeFile } from "node:fs/promises"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

// Runs in a tab of the console check. Run on its own with an optional state: node scripts/check-seat-comparison.mjs unknown
export async function checkSeatComparison({ visit, resize, evaluate, wait, send, scheme }, only = "") {
  await send("Emulation.setScrollbarsHidden", { hidden: true })
  const key = async (key, windowsVirtualKeyCode) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, windowsVirtualKeyCode, text: key === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  for (const [state, expected] of [["normal", "+5"], ["first", "One month recorded"], ["unknown", "3 rows have unknown seats"], ["empty", "No seat history yet"]]) {
    if (only && state !== only) continue
    const audience = ["normal", "first"].includes(state) ? "admin" : "customer"
    await visit(audience + "-licenses?tab=subscriptions&state=" + state)
    const button = '[...document.querySelectorAll("button")].find(b => b.innerText === "Compare months")'
    await wait(button)
    await evaluate('document.head.appendChild(document.createElement("style")).textContent = "nextjs-portal { display: none } * { transition: none !important }"')
    await evaluate(button + ".focus()")
    await wait("document.activeElement === " + button)
    await key("Enter", 13)
    await wait("document.body.innerText.includes(" + JSON.stringify(expected) + ")")
    if (state === "normal" || state === "unknown") {
      assert.equal(await evaluate('document.body.innerText.includes("STUDIO:0002")'), audience === "admin")
      assert.ok(await evaluate('Array.from(document.querySelectorAll("tbody .sr-only")).some(el => el.textContent === "2 fewer")'))
    }
    for (const width of [390, 690, 1440]) {
      await resize(width)
      for (const theme of ["light", "dark"]) {
        await scheme(theme)
        await evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(true))))")
        assert.equal(await evaluate("document.documentElement.scrollWidth <= innerWidth"), true, state + " " + width)
        if (process.env.SEAT_PICTURES && (state === "normal" || state === "unknown")) {
          const { data } = await send("Page.captureScreenshot", { format: "png", captureBeyondViewport: true })
          await writeFile(process.env.SEAT_PICTURES + "/" + [audience, state, width, theme].join("-") + ".png", Buffer.from(data, "base64"))
        }
      }
    }
    if (state === "normal") {
      await key("Tab", 9)
      await wait('document.activeElement === document.querySelector("section[aria-label=\'Monthly seat comparison\'] select")')
      await key("ArrowUp", 38)
      await wait('document.body.innerText.includes("28.02.2026")')
      await key("Tab", 9)
      await key("ArrowUp", 38)
      await wait('document.body.innerText.includes("25.03.2026") && !document.body.innerText.includes("Month so far")')
    }
    console.log("Checked", audience, state)
  }
  await send("Emulation.setScrollbarsHidden", { hidden: false })
  await scheme("light")
  await resize(1440, 900)
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkSeatComparison(await open(), process.argv[2]) })
}
