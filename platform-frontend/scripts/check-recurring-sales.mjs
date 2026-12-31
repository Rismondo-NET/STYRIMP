import assert from "node:assert/strict"
import { writeFileSync } from "node:fs"
import { join } from "node:path"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

export async function checkRecurringSales({ visit, resize, scheme, wait, evaluate, send }) {
  const main = 'document.querySelector("main").innerText'
  const rows = 'document.querySelectorAll("tbody tr[aria-rowindex]")'
  const open = async (state, text) => {
    await visit("admin-billing?tab=recurring-sales" + (state ? "&state=" + state : ""))
    await wait(main + `.includes(${JSON.stringify(text)})`)
    assert.ok(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), (state || "ready") + " overflow")
  }
  const capture = async name => {
    const dir = process.env.RECURRING_SALES_SCREENSHOTS
    if (dir) writeFileSync(join(dir, name + ".png"), Buffer.from((await send("Page.captureScreenshot")).data, "base64"))
  }
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [1440, 690, 390]) {
      await resize(width)
      await open("", "Calculated 27.12.2026")
      await wait(rows + ".length > 1")
      const ready = await evaluate(main)
      assert.match(ready, /Annual · EUR[\s\S]*Selling price €\s810,00[\s\S]*Monthly · EUR[\s\S]*Selling price €\s270,00/)
      assert.match(ready, /Incomplete estimate\. 1 subscription has no selling price/)
      assert.ok(!ready.includes("may be out of date"))
      await capture(`ready-${theme}-${width}`)
      await open("empty", "No active customers with licenses")
      assert.equal(await evaluate(rows + ".length"), 0)
      await open("error", "Recurring sales could not be loaded")
      assert.equal(await evaluate(rows + ".length"), 0)
      assert.ok(!await evaluate(main + '.includes("No active customers")'), "a failed read is not an empty result")
      await capture(`error-${theme}-${width}`)
      await open("failed", "may be out of date")
      await wait(rows + ".length > 1")
      await capture(`outdated-${theme}-${width}`)
    }
  }
  await resize(1440)
  console.log("Checked recurring sales")
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkRecurringSales(await open()) })
}
