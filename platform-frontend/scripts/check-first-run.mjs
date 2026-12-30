import assert from "node:assert/strict"

/** The first run in the synthetic preview: the steps after setup, and the pages a new administrator or customer person lands on. */
export async function checkFirstRun({ visit, resize, scheme, evaluate, wait, send }) {
  const key = async (key, windowsVirtualKeyCode) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, windowsVirtualKeyCode, text: key === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  const fits = async label => assert.ok(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), label + " overflows")
  const open = async path => {
    await evaluate("window.previousPage = true")
    await send("Page.navigate", { url: (await evaluate("location.origin")) + path })
    await wait('!window.previousPage && document.readyState === "complete"')
  }
  const text = selector => evaluate(`document.querySelector(${JSON.stringify(selector)})?.innerText ?? ""`)
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [1440, 690, 390]) {
      const label = width + "px " + theme
      await resize(width, 900)
      await visit("admin-overview?state=calm")
      await evaluate('localStorage.clear(); true')
      await visit("admin-overview?state=calm")
      await wait('document.querySelector("#next-steps-title")')
      const panel = await text('[aria-labelledby="next-steps-title"]')
      assert.match(panel, /Upload a price list/)
      assert.match(panel, /Upload price list/)
      assert.match(panel, /Set markup/)
      assert.match(panel, /Let customer staff sign in/)
      assert.match(panel, /Hide next steps/)
      assert.doesNotMatch(panel, /Approve the first request/, "a step that waits for sign-in is not listed first")
      assert.deepEqual(await evaluate('[...document.querySelectorAll("[aria-labelledby=next-steps-title] a")].map(a => a.getAttribute("href"))'),
        ["price-lists", "pricing", "customer-sign-in"].map(page => `/preview/${page}?from=overview`))
      await fits(label + " next steps")
      if (width <= 700) assert.ok(await evaluate('[...document.querySelectorAll("[aria-labelledby=next-steps-title] a")].every(a => a.offsetHeight >= 44)'), label + " touch targets")
      // The keyboard reaches the button, hides the panel and leaves the focus on the page title. The choice survives a reload.
      await evaluate('[...document.querySelectorAll("[aria-labelledby=next-steps-title] button")].find(b => b.innerText === "Hide next steps").focus()')
      await key("Enter", 13)
      await wait('!document.querySelector("#next-steps-title")')
      assert.equal(await evaluate("document.activeElement.tagName"), "H1")
      await visit("admin-overview?state=calm")
      await wait('document.querySelector(".overview-standing")')
      assert.equal(await evaluate('Boolean(document.querySelector("#next-steps-title"))'), false)
      await evaluate("localStorage.clear(); true")
    }
  }
  await scheme("light")
  await resize(1440, 900)
  // During setup the same steps carry the same words.
  await visit("admin-overview?state=partial")
  await wait('document.querySelector("#setup-title")')
  const setup = await text('[aria-labelledby="setup-title"]')
  assert.match(setup, /Upload a price list/)
  assert.doesNotMatch(setup, /Check prices|Review price lists/)
  assert.equal(await evaluate('Boolean(document.querySelector("#next-steps-title"))'), false)
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [1440, 690, 390]) {
      await resize(width, 900)
      await open("/preview/role-required")
      await wait(`document.querySelector(".auth-card")`)
      assert.match(await text(".auth-card"), /Setting up STYRIMP yourself\?[\s\S]*Partner Admin[\s\S]*sign in again/)
      assert.match(await evaluate('document.querySelector(".auth-card a[target=_blank]").href'), /\/docs\/APP-MSP\.md#usual-errors$/)
      await fits(width + "px " + theme + " no role")
      await open("/preview/customer-login?state=pending")
      await wait(`document.querySelector(".auth-card")`)
      assert.match(await text(".auth-card"), /approve it and give you a role[\s\S]*does not email you[\s\S]*Tell your partner which account/)
      await fits(width + "px " + theme + " pending")
    }
  }
  await scheme("light")
  await resize(1440, 900)
}
