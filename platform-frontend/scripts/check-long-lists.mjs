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

  // A retry can finish after the user has moved to the filters, even with the target row off screen.
  const search = 'document.querySelector(".activity-filters input")'
  for (const move of ["stay", "filter", "scroll"]) {
    await visit("activity?variant=admin")
    await wait('(scrollTo(0, document.body.scrollHeight), document.body.innerText.includes("End of results"))')
    await evaluate("scrollTo(0, 0)")
    await evaluate(`(() => {
      const json = Response.json.bind(Response)
      let firstId
      let failed = false
      Response.json = (data, init) => {
        if (!data?.items?.[0]?.actor) return json(data, init)
        // The development server can request the first page twice.
        firstId ??= data.items[0].id
        const events = (start, count) => Array.from({ length: count }, (_, i) => ({
          ...data.items[0], id: String(start + i), actor: "Actor " + (start + i),
        }))
        if (data.items[0].id === firstId) return json({ items: events(0, 200), nextCursor: "1" })
        if (!failed) {
          failed = true
          return json({}, { status: 503 })
        }
        return new Promise(resolve => { window.finish = () => resolve(json({ items: events(200, 3), nextCursor: null })) })
      }
      document.querySelector(".activity-filters select[name=area]").value = "devices"
      document.querySelector(".activity-filters").requestSubmit()
    })()`)
    await wait('document.body.innerText.includes("200 events loaded")')
    await wait(`(scrollTo(0, document.body.scrollHeight), ${retry}?.innerText === "Try again")`)
    await evaluate(`${retry}.focus(); ${retry}.click()`)
    await wait("window.finish")
    if (move !== "stay") await evaluate(`${search}.focus({ preventScroll: ${move === "filter"} })`)
    if (move === "scroll") await wait('!document.body.innerText.includes("Actor 199")')
    await evaluate("window.finish()")
    await wait('document.body.innerText.includes("203 events loaded")')
    if (move === "scroll") await evaluate("scrollTo(0, document.body.scrollHeight)")
    await wait('document.body.innerText.includes("Actor 200")')
    if (move === "stay") await wait('document.activeElement.matches(".activity-event") && document.activeElement.innerText.includes("Actor 200")')
    else assert.ok(await evaluate("document.activeElement === " + search), "Activity retry stole focus after " + move)
  }

  await visit("admin-devices?state=inventory")
  await wait('document.querySelector("tbody input")')
  await evaluate(`(() => {
    const json = Response.json.bind(Response)
    const set = URLSearchParams.prototype.set
    window.cursors = []
    URLSearchParams.prototype.set = function(key, value) {
      if (key === "cursor") window.cursors.push(value)
      return set.call(this, key, value)
    }
    let page = 0
    Response.json = (data, init) => {
      if (!data?.items?.[0]?.serialNumber) return json(data, init)
      page++
      if (page === 1) return json({ ...data, items: data.items.slice(0, 40), hasMore: true, nextCursor: "old" })
      if (page === 2) return new Promise(resolve => { window.failPage = () => resolve(json({ error: { message: "Device service unavailable." } }, { status: 503 })) })
      if (page === 3 || page === 5) return json({ ...data, items: data.items.slice(1, 41), hasMore: true, nextCursor: "fresh" })
      if (page === 4 || page === 6) return json({ error: { code: "DEVICE_LIST_EXPIRED", message: "The device list expired." } }, { status: 409 })
      return new Promise(resolve => { window.finish = () => resolve(json({ ...data, items: [...data.items.slice(1), data.items[1]] })) })
    }
    Array.from(document.querySelectorAll("button")).find(b => b.innerText === "Refresh devices").click()
  })()`)
  const locked = 'document.querySelector("tbody tr") && !document.querySelector("tbody input, .device-exports") && document.querySelector("table").ariaRowCount === "-1"'
  await wait('window.failPage && document.body.innerText.includes("40 of 120 rows loaded")')
  assert.ok(await evaluate(locked))
  await evaluate("window.failPage()")
  const refresh = 'document.querySelector("#autopilot-panel-devices [role=alert] button")'
  await wait(refresh)
  assert.ok(await evaluate('document.body.innerText.includes("Device service unavailable.") && ' + locked))
  await evaluate(refresh + ".click()")
  await wait('document.body.innerText.includes("The device list expired.")')
  assert.deepEqual(await evaluate("window.cursors"), ["old", "fresh", "fresh"])
  assert.ok(await evaluate(locked))
  await evaluate(refresh + ".click()")
  await wait("window.finish")
  assert.ok(await evaluate('document.body.innerText.includes("DEMO-001") && ' + locked))
  await evaluate("window.finish()")
  await wait('document.querySelector("tbody input") && document.querySelector(".device-exports")')
  assert.ok(await evaluate('document.querySelector(".autopilot-stats").innerText.includes("119 devices") && document.querySelector("table").ariaRowCount === "120"'))
  assert.deepEqual(await evaluate("window.cursors"), ["old", "fresh", "fresh"])

  for (const away of [false, true]) {
    await visit("admin-devices?state=inventory")
    await wait('document.querySelector("tbody input")')
    await evaluate(`(() => {
      const json = Response.json.bind(Response)
      let page = 0
      Response.json = (data, init) => {
        if (!data?.items?.[0]?.serialNumber) return json(data, init)
        const start = page++ * 200
        const items = Array.from({ length: 200 }, (_, i) => ({
          ...data.items[0], id: String(start + i), serialNumber: "S" + (600 - start - i),
        }))
        const answer = json({ ...data, items, totalCount: 600, hasMore: page < 3, nextCursor: page < 3 ? String(page) : null })
        if (!start) return answer
        return new Promise(resolve => { window.next = () => { window.next = null; resolve(answer) } })
      }
      Array.from(document.querySelectorAll("button")).find(b => b.innerText === "Refresh devices").click()
    })()`)
    await wait('window.next && document.body.innerText.includes("200 of 600 rows loaded")')
    await evaluate('document.querySelector("th[aria-label=Serial] button").click()')
    await evaluate('window.row = document.querySelectorAll("tbody [aria-haspopup=dialog]")[3]; row.focus(); window.next()')
    await wait('window.next && document.body.innerText.includes("400 of 600 rows loaded")')
    assert.ok(await evaluate('document.activeElement === row && row.closest("tr").ariaRowIndex === "5" && row.innerText.includes("S597")'))
    if (away) {
      await evaluate("new Promise(done => { addEventListener('scroll', () => requestAnimationFrame(done), { once: true }); scrollTo(0, 1200) })")
      assert.ok(await evaluate("row.getBoundingClientRect().bottom < 0"))
    }
    await evaluate("window.next()")
    await wait('document.querySelector(".device-exports") && document.querySelector("table").ariaRowCount === "601"')
    if (away) {
      await evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))")
      assert.ok(await evaluate("document.activeElement === row && (row.getBoundingClientRect().bottom < 0 || row.getBoundingClientRect().top > innerHeight)"), "The final sort moved the page to a row the user had left")
      continue
    }
    await wait('document.activeElement === row && row.closest("tr").ariaRowIndex === "598" && row.getBoundingClientRect().top > 0 && row.getBoundingClientRect().bottom <= innerHeight + 1')
    await send("Input.dispatchKeyEvent", { type: "keyDown", key: "ArrowDown", windowsVirtualKeyCode: 40 })
    await wait('document.activeElement.innerText.includes("S598") && document.activeElement.matches("tbody [aria-haspopup=dialog]")')
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkLongLists(await open()) })
}
