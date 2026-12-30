import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

// Exercise the same in-memory responses as the demo, with more events and a delayed device page.
export async function checkLongLists({ visit, resize, evaluate, wait, send }) {
  await resize(1440, 900)
  await visit("activity?variant=admin&state=error")
  const retry = 'document.querySelector(".table-pagination-row button")'
  await wait(retry)
  await evaluate(retry + ".focus()")
  for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key: "Enter", windowsVirtualKeyCode: 13 })
  await wait('document.querySelector("[role=alert]") && ' + retry + '?.getAttribute("aria-disabled") === "false"')
  assert.ok(await evaluate("document.activeElement === " + retry))

  await visit("activity?variant=admin")
  await wait('document.querySelector(".activity-event")')
  await evaluate(`(() => {
    const json = Response.json.bind(Response)
    Response.json = (data, init) => data?.items?.[0]?.actor ? json({
      items: Array.from({ length: 1500 }, (_, i) => ({
        ...data.items[0], id: String(i), actor: "Actor " + i,
        createdAt: new Date(Date.UTC(2026, 11, 26, 10, -i * 30)).toISOString(),
      })), nextCursor: null,
    }) : json(data, init)
    document.querySelector(".activity-filters select[name=area]").value = "devices"
    document.querySelector(".activity-filters").requestSubmit()
  })()`)
  await wait('document.body.innerText.includes("1500 events loaded")')
  assert.ok(await evaluate('Number(document.querySelector("table").ariaRowCount) > 1501'), "day headings count as rows")
  await evaluate('document.querySelector(".activity-event a").focus(); scrollTo(0, document.body.scrollHeight)')
  await wait('document.body.innerText.includes("Actor 1499")')
  assert.ok(await evaluate('document.querySelectorAll("tbody tr").length < 60'))
  assert.ok(await evaluate('document.activeElement.matches(".activity-event a")'))

  await visit("admin-devices?state=inventory")
  await wait('document.querySelector("tbody input")')
  await evaluate(`(() => {
    const json = Response.json.bind(Response)
    let page = 0
    Response.json = (data, init) => {
      if (!data?.items?.[0]?.serialNumber) return json(data, init)
      page++
      if (page === 1) return json({ ...data, items: data.items.slice(0, 40), hasMore: true, nextCursor: "second" })
      if (page === 2) return new Promise(resolve => { window.failPage = () => resolve(json({}, { status: 503 })) })
      return json({ ...data, items: data.items.slice(40) })
    }
    Array.from(document.querySelectorAll("button")).find(b => b.innerText === "Refresh devices").click()
  })()`)
  await wait('window.failPage && document.body.innerText.includes("40 of 120 devices loaded")')
  assert.ok(await evaluate('document.querySelector("tbody tr") && !document.querySelector("tbody input, .device-exports")'))
  await evaluate("window.failPage()")
  const retryPage = '[...document.querySelectorAll("button")].find(b => b.innerText === "Retry page")'
  await wait(retryPage)
  assert.ok(await evaluate('document.querySelector("tbody tr") && !document.querySelector("tbody input, .device-exports")'))
  await evaluate(retryPage + ".click()")
  await wait('document.querySelector("tbody input") && document.querySelector(".device-exports")')
  assert.ok(await evaluate('document.querySelector(".autopilot-stats").innerText.includes("120 devices")'))
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkLongLists(await open()) })
}
