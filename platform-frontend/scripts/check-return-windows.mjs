import assert from "node:assert/strict"

// A screen-reader label below the fold must scroll with its row, without extending the dialog.
export async function checkBellScroll({ visit, resize, evaluate, wait }) {
  await resize(390, 520)
  await visit("admin-overview?state=windows")
  await evaluate('document.querySelector(".topbar-button[title=\\"Needs your attention\\"]").click()')
  await wait('document.querySelectorAll(".attention-panel[open] .attention-group li .sr-only").length >= 6')
  const sizes = await evaluate(`(() => {
    const panel = document.querySelector(".attention-panel[open]")
    const list = panel.querySelector(".attention-body")
    const height = panel.scrollHeight
    panel.scrollTop = height
    list.scrollTop = list.scrollHeight
    const last = [...list.querySelectorAll("li")].at(-1)
    return { height, visible: panel.clientHeight, outer: panel.scrollTop, inner: list.scrollTop,
      bottom: last.getBoundingClientRect().bottom - list.getBoundingClientRect().bottom }
  })()`)
  assert.equal(sizes.height, sizes.visible, "the bell dialog has no second scrollbar")
  assert.equal(sizes.outer, 0)
  assert.ok(sizes.inner > 0 && Math.abs(sizes.bottom) <= 2, "the list scrolls to the last row without blank space")
  await evaluate('document.querySelector(".attention-panel[open]").close()')
}

// Return windows with fictional data: Overview alerts for all customers and for one, the bell, the subscription filter, old data,
// alerts and rows that end by themselves, in both themes and three widths.
export async function checkReturnWindows({ visit, resize, evaluate, wait, scheme }) {
  await checkBellScroll({ visit, resize, evaluate, wait })
  const rows = '[...document.querySelectorAll("tbody tr")]'
  const texts = `${rows}.map(row => row.innerText)`
  const noOverflow = async label => assert.equal(await evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth"), 0, label + ": no sideways scrolling")
  const alertTexts = 'document.querySelectorAll("#attention .attention-rows li").length > 0 && [...document.querySelectorAll("#attention .attention-rows li")].map(li => li.querySelector("a").innerText)'
  const isWindow = text => /Return window open|return windows close/.test(text)

  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [1440, 690, 390]) {
      await resize(width)
      const label = `${theme} ${width}px`

      // All customers: the earliest deadline leads, subscriptions are named, and old deadlines remain separate from the sync alert.
      await visit("admin-overview?state=windows")
      await wait('document.querySelectorAll("#attention .attention-rows li").length > 3')
      const alerts = await evaluate(alertTexts)
      const windows = alerts.filter(isWindow)
      assert.equal(windows.length, 2, label + ": two window alerts\n" + alerts.join("\n"))
      assert.ok(windows[0].includes("2 return windows close within 48 hours: Microsoft 365 Business Standard until 21.04.2026, 01:00 Vienna time; Exchange Online (Plan 1) until 21.04.2026, 14:00 Vienna time."), windows[0])
      assert.ok(windows[1].includes("Return window open until 21.04.2026, 10:30 Vienna time: Teams Premium."), windows[1])
      assert.ok(windows[0].includes("Last synced 20.04.2026, 20:00."), "the alert says when the data was synced")
      for (const text of windows) assert.ok(text.includes("Prepare a change in Subscriptions to see how many seats can be returned."), text)
      assert.ok(windows.every(text => !/\d+ seats?\b/.test(text)), "no seat number is promised")
      assert.ok(alerts.indexOf(windows[0]) < alerts.indexOf(windows[1]), "most urgent first")
      const sync = alerts.filter(text => text.includes("Licenses were last synced on 17.04.2026, 12:00"))
      assert.equal(sync.length, 1, label + ": one alert about the sync\n" + alerts.join("\n"))
      assert.doesNotMatch(sync[0], /return window/)
      const recorded = alerts.find(text => text.includes("Recorded return deadline 21.04.2026, 13:00 Vienna time: Project Plan 3"))
      assert.match(recorded, /Based on data from 17.04.2026, 12:00 Vienna time, not confirmed since/)
      assert.match(recorded, /Sync licenses before/)
      assert.doesNotMatch(recorded, /open until|seats can be returned/)
      assert.ok(await evaluate('[...document.querySelectorAll("#attention a")].some(a => a.innerText.includes("Recorded return deadline") && a.hash === "#sync")'))
      assert.ok(await evaluate('[...document.querySelectorAll("#attention .attention-rows a")].filter(a => /Review return windows/.test(a.innerText)).every(a => a.href.includes("renewal=window"))'), "the link opens the filtered list")
      assert.ok(await evaluate('[...document.querySelectorAll("#attention .attention-rows a")].every(a => a.offsetHeight >= 44)'), "rows are large enough to tap")
      await noOverflow(label + " overview")

      // One customer: the same windows, and the bell has them.
      await visit("admin-overview?customerId=cust-1&state=windows")
      await wait('document.querySelectorAll("#attention .attention-rows li").length > 0')
      const own = (await evaluate(alertTexts)).filter(isWindow)
      assert.equal(own.length, 1, label + ": one customer, one window alert")
      assert.ok(own[0].includes("2 return windows close within 48 hours: Microsoft 365 Business Standard until 21.04.2026, 01:00 Vienna time;"), own[0])
      await evaluate('document.querySelector(".topbar-button[aria-label^=\\"Needs your attention\\"]").click()')
      await wait('document.querySelector("dialog[open]")?.innerText.includes("2 return windows close within 48 hours")')
      await evaluate('document.querySelector("dialog[open]").close()')
      await noOverflow(label + " one customer")

      // Licenses: the filter exists for partner staff, shows every open window, and says what the list does not know.
      await visit("admin-licenses?tab=subscriptions&renewal=window&state=windows")
      await wait(`${rows}.length === 3`)
      const listed = await evaluate(texts)
      // Earliest deadline first, not the order of seats.
      for (const [index, name] of ["Business Standard", "Exchange Online", "Teams Premium"].entries()) assert.ok(listed[index].includes(name), label + ": " + listed.join(" | "))
      const note = await evaluate('document.querySelector(".license-console-operational-note")?.innerText ?? ""')
      assert.ok(note.includes("open until the time shown under Current term, in Vienna time") && note.includes("how many seats can be returned"), note)
      assert.ok(!/\b\d+ seats?\b/.test(note), "the note promises no seats")
      assert.ok(listed.join("\n").includes("Can be cancelled until 21.04.2026, 01:00"))
      assert.ok(await evaluate('document.querySelector("details:has(select) select")?.value === "window"'))
      assert.ok(await evaluate('[...document.querySelector("details:has(select) select").options].some(option => option.value === "window" && option.text === "Return window open")'))
      assert.ok(await evaluate('[...document.querySelectorAll("button")].some(b => b.getAttribute("aria-label") === "Remove filter Return window open")'))
      await noOverflow(label + " licenses")

      // Old data: nothing is listed as open, and the page says why. It does not point to a button that may be off.
      await visit("admin-licenses?tab=subscriptions&renewal=window&state=windows-stale")
      await wait('document.body.innerText.includes("Sync needed to check the window")')
      assert.equal(await evaluate(rows + ".length"), 0, label + ": no row of old data")
      assert.ok(await evaluate('document.body.innerText.includes("Licenses were last synced on 17.04.2026, 12:00.")'))
      assert.ok(await evaluate('!document.body.innerText.includes("Sync now, then open this filter again")'))
      assert.ok(await evaluate('!document.querySelector(".license-console-operational-note")?.innerText.includes("open until")'))
      await noOverflow(label + " licenses with old data")

      // Overview of one customer with old data: the sync warning and the recorded deadlines.
      await visit("admin-overview?customerId=cust-1&state=windows-stale")
      await wait('document.querySelectorAll("#attention .attention-rows li").length > 0')
      const oldOwn = await evaluate(alertTexts)
      assert.equal(oldOwn.filter(text => /Licenses were last synced on 17\.04\.2026, 12:00/.test(text)).length, 1, oldOwn.join("\n"))
      assert.ok(oldOwn.some(text => text.includes("2 recorded return deadlines") && text.includes("21.04.2026, 01:00 Vienna time")), oldOwn.join("\n"))
      assert.ok(!oldOwn.some(isWindow), "old data shows no open window")
    }
  }
  await scheme("light")
  await resize(1440)

  // An alert ends by itself when its deadline passes while the page stays open. The clock is the server's, counted on from the read.
  await visit("admin-overview?state=windows-closing")
  await wait('document.querySelectorAll("#attention .attention-rows li").length > 0')
  assert.ok((await evaluate(alertTexts)).some(text => text.includes("Return window open until 20.04.2026, 20:15 Vienna time: Microsoft 365 Business Standard.")))
  await wait('![...document.querySelectorAll("#attention a")].some(a => a.innerText.includes("Return window open"))')

  // Rows of the list leave by themselves at their deadline, on the server's clock, and the counts follow.
  await visit("admin-licenses?tab=subscriptions&renewal=window&state=windows-paged")
  await wait(`${rows}.length === 4`)
  assert.ok(await evaluate('document.body.innerText.includes("4 of 4 subscriptions")'))
  await wait(`${rows}.length === 3`)
  assert.ok(await evaluate('document.body.innerText.includes("3 of 3 subscriptions")'), "the count follows the row that closed")
  assert.ok(!(await evaluate(texts)).join(" ").includes("Closing soon"))
  // The drawer of an open window says so. It closes with its row once the answer is old, instead of keeping its claim.
  await evaluate(`${rows}.find(row => row.innerText.includes("Business Standard")).querySelectorAll("td")[1].click()`)
  await wait('document.querySelector("dialog[open]")?.innerText.includes("Can be cancelled until 21.04.2026, 01:00")')
  const phase = value => evaluate(`window.dispatchEvent(new CustomEvent("preview-window-phase", { detail: "${value}" })); window.dispatchEvent(new Event("focus")); true`)
  // A failed refresh keeps the last answer within its limits, drawer included.
  await phase("failed")
  await wait('performance.getEntriesByType("mark").some(m => m.name.endsWith("#failed"))')
  assert.equal(await evaluate(rows + ".length"), 3, "a failed refresh keeps the last answer within its limits")
  assert.ok(await evaluate('document.querySelector("dialog[open]").innerText.includes("Can be cancelled until 21.04.2026, 01:00")'))
  await phase("stale")
  await wait('document.body.innerText.includes("Sync needed to check the window")')
  assert.equal(await evaluate(rows + ".length"), 0, "an answer about old data removes the rows")
  await wait('!document.querySelector("dialog[open]")')

  // Customers get no new filter, and the address does not switch it on.
  await visit("customer-licenses?tab=subscriptions&renewal=window&state=windows")
  await wait(`${rows}.length > 3`)
  assert.ok(await evaluate('![...document.querySelector("details:has(select) select").options].some(option => option.value === "window")'))
  assert.ok(await evaluate('!document.body.innerText.includes("Return window open")'))
}
