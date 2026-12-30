import assert from "node:assert/strict"

// Return windows with fictional data: Overview alerts, the subscription filter and the case of old data, in both themes and three widths.
export async function checkReturnWindows({ visit, resize, evaluate, wait, scheme }) {
  const rows = '[...document.querySelectorAll("tbody tr")]'
  const texts = `${rows}.map(row => row.innerText)`
  const noOverflow = async label => assert.equal(await evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth"), 0, label + ": no sideways scrolling")

  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [1440, 690, 390]) {
      await resize(width)
      const label = `${theme} ${width}px`

      // Overview: the earliest deadline leads, the old sync asks for a sync, and no alert promises a number of seats.
      await visit("admin-overview?state=windows")
      await wait('document.querySelectorAll("#attention .attention-rows li").length > 3')
      const alerts = await evaluate('[...document.querySelectorAll("#attention .attention-rows li")].map(li => li.querySelector("a").innerText)')
      const windows = alerts.filter(text => /return windows?\b/i.test(text))
      assert.equal(windows.length, 3, label + ": three window alerts\n" + alerts.join("\n"))
      assert.ok(windows[0].includes("2 return windows close within 48 hours. The first is open until 21.04.2026, 01:00 (Vienna)."), windows[0])
      assert.ok(windows[1].includes("Return window open until 21.04.2026, 10:30 (Vienna)."), windows[1])
      assert.ok(windows[2].includes("Sync needed to check a return window. Licenses were last synced on 17.04.2026, 12:00."), windows[2])
      assert.ok(windows[0].includes("Last synced 20.04.2026, 20:00."), "the alert says when the data was synced")
      assert.ok(!windows[2].includes("open until"), "old data never shows an open window")
      for (const text of windows.slice(0, 2)) assert.ok(text.includes("Prepare a change in Subscriptions to see how many seats can be returned."), text)
      assert.ok(windows.every(text => !/\d+ seats?\b/.test(text)), "no seat number is promised")
      assert.ok(alerts.indexOf(windows[0]) < alerts.indexOf(windows[1]), "most urgent first")
      assert.ok(await evaluate('[...document.querySelectorAll("#attention .attention-rows a")].filter(a => /Review return windows/.test(a.innerText)).every(a => a.href.includes("renewal=window"))'), "the link opens the filtered list")
      assert.ok(await evaluate('[...document.querySelectorAll("#attention .attention-rows a")].every(a => a.offsetHeight >= 44)'), "rows are large enough to tap")
      await noOverflow(label + " overview")

      // Licenses: the filter exists for partner staff, shows every open window, and says what the list does not know.
      await visit("admin-licenses?tab=subscriptions&renewal=window&state=windows")
      await wait(`${rows}.length === 3`)
      const listed = await evaluate(texts)
      // Earliest deadline first, not the order of seats.
      for (const [index, name] of ["Business Standard", "Exchange Online", "Teams Premium"].entries()) assert.ok(listed[index].includes(name), label + ": " + listed.join(" | "))
      const note = await evaluate('document.querySelector(".license-console-operational-note")?.innerText ?? ""')
      assert.ok(note.includes("open until the time shown under Renewal (Vienna)") && note.includes("how many seats can be returned"), note)
      assert.ok(!/\b\d+ seats?\b/.test(note), "the note promises no seats")
      assert.ok((await evaluate(rows + '.map(row => row.innerText).join("\\n")')).includes("Can be cancelled until 21.04.2026, 01:00"))
      assert.ok(await evaluate('document.querySelector("details:has(select) select")?.value === "window"'))
      assert.ok(await evaluate('[...document.querySelector("details:has(select) select").options].some(option => option.value === "window" && option.text === "Return window open")'))
      assert.ok(await evaluate('[...document.querySelectorAll("button")].some(b => b.getAttribute("aria-label") === "Remove filter Return window open")'))
      await noOverflow(label + " licenses")

      // Old data: nothing is listed as open, and the page says why.
      await visit("admin-licenses?tab=subscriptions&renewal=window&state=windows-stale")
      await wait('document.body.innerText.includes("Sync needed to check the window")')
      assert.equal(await evaluate(rows + ".length"), 0, label + ": no row of old data")
      assert.ok(await evaluate('document.body.innerText.includes("Licenses were last synced on 17.04.2026, 12:00. Sync now, then open this filter again.")'))
      assert.ok(await evaluate('!document.querySelector(".license-console-operational-note")?.innerText.includes("open until")'))
      await noOverflow(label + " licenses with old data")
    }
  }
  await scheme("light")
  await resize(1440)

  // Customers get no new filter, and the address does not switch it on.
  await visit("customer-licenses?tab=subscriptions&renewal=window&state=windows")
  await wait(`${rows}.length > 3`)
  assert.ok(await evaluate('![...document.querySelector("details:has(select) select").options].some(option => option.value === "window")'))
  assert.ok(await evaluate('!document.body.innerText.includes("Return window open")'))
}
