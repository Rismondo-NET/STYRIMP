import assert from "node:assert/strict"
import { writeFile } from "node:fs/promises"
import { fileURLToPath } from "node:url"
import { setTimeout as delay } from "node:timers/promises"
import { withPreview } from "./console-browser.mjs"

// Runs in a tab of the console check. Run on its own: node scripts/check-favourites.mjs
// Set FAVOURITE_PICTURES to a folder to keep a picture of every width and theme.
export async function checkFavourites({ visit, resize, evaluate, wait, send, scheme }) {
  await send("Emulation.setScrollbarsHidden", { hidden: true })
  const stars = '[...document.querySelectorAll("button.license-favourite")]'
  const star = title => `${stars}.find(b => b.getAttribute("aria-label") === ${JSON.stringify(`Add ${title} to favourites`)})`
  const pressed = async title => await evaluate(`${star(title)}?.getAttribute("aria-pressed")`)
  const titles = () => evaluate('[...document.querySelectorAll(".license-catalog-table tbody tr strong")].map(e => e.textContent)')
  const filter = '[...document.querySelectorAll(".license-catalog-filters label")].find(l => l.innerText.startsWith("Favourites"))'
  const count = () => evaluate(`${filter}?.innerText`)
  const key = async (name, code) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key: name, windowsVirtualKeyCode: code, text: name === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  const open = async (audience, state = "") => {
    await visit(`${audience}-licenses?tab=shop${state && "&state=" + state}`)
    await wait('document.querySelector(".license-catalog-table tbody tr")')
  }
  const E3 = "Microsoft 365 E3", PREMIUM = "Microsoft 365 Business Premium", E5 = "Microsoft 365 E5"

  for (const audience of ["customer", "admin"]) {
    await resize(1280)
    await open(audience)
    await wait(star(E3))
    // The list saved on the server shows as pressed stars and in the count, whatever the person may request.
    assert.equal(await pressed(E3), "true")
    assert.equal(await pressed(PREMIUM), "true")
    assert.equal(await pressed(E5), "false")
    assert.equal(await count(), "Favourites (2)")
    assert.equal(await evaluate(`${filter}.querySelector("input").getAttribute("role")`), "switch")
    // The order of the list does not change when something is marked.
    const order = await titles()
    await evaluate(`${star(E5)}.click()`)
    assert.equal(await pressed(E5), "true", "the star changes at once")
    assert.equal(await count(), "Favourites (3)", "the count changes at once")
    assert.deepEqual(await titles(), order)

    // The Favourites filter shows the marked licenses in the normal order and keeps an unmarked one in place until the filters change.
    await evaluate(`${filter}.querySelector("input").click()`)
    await wait('document.querySelectorAll(".license-catalog-table tbody tr").length === 3')
    assert.deepEqual(await titles(), order.filter(title => [E3, PREMIUM, E5].includes(title)))
    await evaluate(`${star(E5)}.click()`)
    assert.equal(await pressed(E5), "false")
    assert.equal(await count(), "Favourites (2)")
    assert.equal(await evaluate('document.querySelectorAll(".license-catalog-table tbody tr").length'), 3)
    await evaluate(`${star(E5)}.click()`)
    assert.equal(await pressed(E5), "true")
    await evaluate(`${star(E5)}.click()`)
    await evaluate(`${filter}.querySelector("input").click()`)
    await evaluate(`${filter}.querySelector("input").click()`)
    await wait('document.querySelectorAll(".license-catalog-table tbody tr").length === 2')
    assert.ok(await evaluate('document.querySelector(".license-catalog-count button")?.innerText === "Clear filters"'))
    await evaluate('[...document.querySelectorAll(".license-catalog-count button")].find(b => b.innerText === "Clear filters").click()')
    await wait('document.querySelector(".license-catalog-table tbody tr[aria-hidden]") && document.body.innerText.includes("50 of 55 licenses")')

    // Keyboard: the star is a button in the tab order and Enter changes it.
    await evaluate(`${star(E5)}.focus()`)
    await key("Enter", 13)
    assert.equal(await pressed(E5), "true")
    assert.equal(await evaluate(`document.activeElement === ${star(E5)}`), true)
    await key("Enter", 13)
    assert.equal(await pressed(E5), "false")
    const outline = await evaluate(`(() => { const s = getComputedStyle(${star(E5)}); return s.outlineStyle === "solid" && parseFloat(s.outlineWidth) >= 2 })()`)
    assert.ok(outline, "visible keyboard focus")
    console.log("Checked favourites", audience)
  }

  // A person who can see the catalogue but not request keeps favourites too: stars and filter, no request column.
  await visit("customer-licenses?tab=shop&mode=view_only")
  await wait(star(E3))
  assert.equal(await evaluate('[...document.querySelectorAll("button")].some(b => b.innerText === "Add to request")'), false)
  assert.equal(await pressed(E3), "true")
  assert.equal(await count(), "Favourites (2)")
  await evaluate(`${star(E5)}.click()`)
  assert.equal(await pressed(E5), "true")
  assert.equal(await count(), "Favourites (3)")

  // A quick double click ends in the state on screen, also when the first save is still on its way.
  await open("customer", "favourites-slow")
  await wait(star(E5))
  for (const gap of [0, 40]) {
    await evaluate(`${star(E5)}.click()`)
    if (gap) await delay(gap)
    await evaluate(`${star(E5)}.click()`)
    assert.equal(await pressed(E5), "false")
    await delay(1700)
    assert.equal(await pressed(E5), "false", "the double click stays undone")
    assert.equal(await count(), "Favourites (2)")
  }
  await evaluate(`${star(E5)}.click()`)
  await delay(1000)
  assert.equal(await pressed(E5), "true", "one click stays")

  // A save that fails is undone with a plain message, and it says what to do.
  await open("customer", "favourites-save-error")
  await wait(star(E5))
  await evaluate(`${star(E5)}.click()`)
  assert.equal(await pressed(E5), "true")
  await wait('document.querySelector(".license-favourite-notice[role=alert]")')
  assert.equal(await pressed(E5), "false", "undone")
  assert.equal(await count(), "Favourites (2)")
  assert.equal(await evaluate('document.querySelector(".license-favourite-notice").innerText.replace(" Dismiss", "")'),
    "Could not add Microsoft 365 E5 to favourites. Your list is unchanged. Try again.")
  await evaluate(`${star(E3)}.click()`)
  assert.equal(await evaluate('document.querySelector(".license-favourite-notice[role=alert]")'), null, "a new change clears the message")
  await wait('document.querySelector(".license-favourite-notice[role=alert]")')
  assert.equal(await pressed(E3), "true", "undone to the saved state")
  await evaluate('[...document.querySelectorAll(".license-favourite-notice button")].find(b => b.innerText === "Dismiss").click()')
  assert.equal(await evaluate('document.querySelector(".license-favourite-notice")'), null)

  // A list that cannot be read never blocks the catalogue: no stars, no filter, one message.
  await open("customer", "favourites-error")
  await wait('document.querySelector(".license-favourite-notice")')
  assert.equal(await evaluate('document.querySelectorAll("button.license-favourite").length'), 0)
  assert.equal(await evaluate(`${filter} === undefined`), true)
  assert.equal(await evaluate('document.querySelectorAll(".license-favourite-notice").length'), 1)
  assert.equal(await evaluate('document.querySelector(".license-favourite-notice").innerText.replace(" Retry favourites", "")'),
    "Could not load your favourites, so the stars are hidden. The catalogue still works.")
  assert.ok(await evaluate('document.body.innerText.includes("50 of 55 licenses")'))
  assert.ok(await evaluate('[...document.querySelectorAll("button")].some(b => b.innerText === "Add to request" && !b.disabled)'))
  await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText === "Retry favourites").click()')
  await delay(500)
  assert.equal(await evaluate('document.querySelectorAll(".license-favourite-notice").length'), 1)

  // Nothing saved yet: the filter says how to add one.
  await open("customer", "favourites-empty")
  await wait(star(E3))
  assert.equal(await count(), "Favourites (0)")
  await evaluate(`${filter}.querySelector("input").click()`)
  await wait('document.querySelector(".empty-panel-title")?.innerText === "No favourites yet"')
  assert.equal(await evaluate('document.querySelector(".empty-panel-copy").innerText'),
    "Select the star next to a license to keep it here. Your favourites are saved for this customer and follow you to every device.")
  assert.equal(await evaluate('document.querySelector(".license-catalog-count button")?.innerText'), "Clear filters")

  // Saved offers that left the price list are not stars, but they count toward the limit. They are listed apart and can be removed.
  await open("customer", "favourites-unavailable")
  await wait(star(E3))
  await wait('document.querySelector(".license-favourite-unavailable")')
  const gone = 'document.querySelector(".license-favourite-unavailable")'
  assert.equal(await count(), "Favourites (2)", "offers that left the list are not counted as stars")
  assert.equal(await evaluate(`${gone}.querySelector("summary").innerText`), "3 saved favourites are no longer in the price list")
  assert.equal(await evaluate(`${gone}.open`), false, "closed until asked for")
  await evaluate(`${gone}.querySelector("summary").focus()`)
  await key("Enter", 13)
  assert.equal(await evaluate(`${gone}.open`), true, "the keyboard opens it")
  assert.ok(await evaluate(`${gone}.innerText.includes("toward the limit of 200 favourites")`))
  assert.deepEqual(await evaluate(`[...${gone}.querySelectorAll("li button")].map(b => b.getAttribute("aria-label"))`), [
    "Remove CFQ7TTC0RETIRED:0001 from favourites", "Remove CFQ7TTC0LEGACY:0002 from favourites", "Remove CFQ7TTC0OLDER:0003 from favourites"])
  assert.equal(await evaluate(`${gone}.querySelector("ul").getAttribute("aria-label")`), "Favourites that are no longer in the price list")
  await evaluate(`${gone}.querySelector("li button").focus()`)
  await key("Enter", 13)
  await wait(`${gone}.querySelectorAll("li").length === 2`)
  assert.equal(await evaluate(`${gone}.querySelector("summary").innerText`), "2 saved favourites are no longer in the price list")
  assert.ok(await evaluate(`${gone}.contains(document.activeElement) && document.activeElement.tagName === "BUTTON"`), "focus stays in the list")
  await wait('[...document.querySelectorAll("[role=status]")].some(e => e.innerText === "Removed from favourites.")')
  await evaluate('[...document.querySelectorAll(".license-favourite-unavailable button")].find(b => b.innerText.startsWith("Remove all")).click()')
  await wait(`!${gone}`)
  assert.equal(await evaluate('document.activeElement.type === "checkbox" && document.activeElement.closest("label")?.innerText.startsWith("Favourites")'), true, "focus goes to the Favourites switch")
  await wait('[...document.querySelectorAll("[role=status]")].some(e => e.innerText === "Removed 2 favourites.")')
  assert.equal(await count(), "Favourites (2)")
  await open("customer")
  await wait(star(E3))
  assert.equal(await evaluate(`${gone} === null`), true, "nothing is shown when no saved offer has left the list")

  // Focus follows a removal only while it was lost with the removed button. A person who went on to the search field stays there.
  const search = 'document.querySelector("input[placeholder=\'Search licenses\']")'
  await open("customer", "favourites-unavailable")
  await wait(gone)
  await evaluate(`${gone}.open = true`)
  await evaluate(`${gone}.querySelector("li button").focus()`)
  await key("Enter", 13)
  await evaluate(`${search}.focus()`)
  await wait(`${gone}.querySelectorAll("li").length === 2`)
  await delay(150)
  assert.equal(await evaluate(`document.activeElement === ${search}`), true, "focus stays in the search field")
  // The same sentence twice in a row is announced twice: the line is emptied in between.
  const line = 'document.querySelector(".license-catalog-count").previousElementSibling'
  await evaluate(`window.said = []; new MutationObserver(() => window.said.push(${line}.textContent)).observe(${line}, { childList: true, characterData: true, subtree: true })`)
  await evaluate(`${gone}.querySelector("li button").click()`)
  await wait(`${gone}.querySelectorAll("li").length === 1`)
  await wait('window.said.includes("Removed from favourites.")')
  await evaluate(`${gone}.querySelector("li button").click()`)
  await wait(`!${gone}`)
  await wait('window.said.filter(text => text === "Removed from favourites.").length === 2')
  assert.ok(await evaluate('window.said.includes("")'), "emptied between the two announcements")

  // A run that fails for one entry reports once for the whole run and never says the list is unchanged.
  await open("customer", "favourites-unavailable-partial")
  await wait(gone)
  await evaluate(`${gone}.open = true`)
  await evaluate(`[...${gone}.querySelectorAll("button")].find(b => b.innerText.startsWith("Remove all")).click()`)
  await wait('document.querySelector(".license-favourite-notice[role=alert]")')
  await wait(`${gone}.querySelectorAll("li").length === 1`)
  assert.equal(await evaluate('document.querySelector(".license-favourite-notice[role=alert]").innerText.replace(/\\s+/g, " ")'),
    "Removed 2 of 3. The other one is still saved. Try again. Dismiss")
  assert.deepEqual(await evaluate(`[...${gone}.querySelectorAll("li button")].map(b => b.getAttribute("aria-label"))`), ["Remove CFQ7TTC0LEGACY:0002 from favourites"])
  assert.equal(await evaluate(`${gone}.contains(document.activeElement)`), true, "focus stays in the panel")
  await wait('[...document.querySelectorAll("[role=status]")].some(e => e.innerText === "Removed 2 favourites.")')
  // Removing the one that fails reports that it could not be removed.
  await evaluate(`${gone}.querySelector("li button").click()`)
  await wait('document.querySelector(".license-favourite-notice[role=alert]")?.innerText.includes("Could not remove this license from favourites")')

  // Layout and colour at phone, foldable and desktop widths.
  for (const state of ["", "favourites-empty", "favourites-unavailable"]) {
    await open("customer", state)
    await wait(star(E3))
    // The old entries are read after the stars, so the panel may arrive a moment later.
    if (state === "favourites-unavailable") { await wait(gone); await evaluate(`${gone}.open = true`) }
    for (const width of [390, 690, 1440]) {
      await resize(width)
      for (const theme of ["light", "dark"]) {
        await scheme(theme)
        await evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(true))))")
        if (state === "favourites-unavailable") {
          const panel = await evaluate(`(() => {
            const box = ${gone}.getBoundingClientRect()
            const buttons = [...${gone}.querySelectorAll("button, summary")].map(b => b.getBoundingClientRect())
            const ids = [...${gone}.querySelectorAll(".detail-mono")]
            return { left: box.left, right: box.right, overflow: document.documentElement.scrollWidth - innerWidth,
              small: buttons.filter(r => r.height < (innerWidth <= 700 ? 44 : 24) || r.width < (innerWidth <= 700 ? 44 : 24)).length,
              cut: ids.filter(e => e.scrollWidth > e.clientWidth).length, ink: getComputedStyle(${gone}.querySelector("p")).color, paper: getComputedStyle(${gone}).backgroundColor }
          })()`)
          const label = `unavailable ${width}px ${theme}`
          assert.equal(panel.overflow, 0, label + " overflow")
          assert.ok(panel.left >= 0 && panel.right <= width, label + " panel inside the screen")
          assert.equal(panel.small, 0, label + " targets")
          assert.equal(panel.cut, 0, label + " identifiers cut off")
          assert.notEqual(panel.ink, panel.paper, label + " text is visible")
          continue
        }
        const layout = await evaluate(`(() => {
          const rect = ${star(E3)}.getBoundingClientRect()
          const unmarked = ${stars}.find(b => b !== ${star(E3)} && b.ariaPressed === "false")
          const filters = document.querySelector(".license-catalog-filters").getBoundingClientRect()
          const toggle = ${filter}.getBoundingClientRect()
          return { overflow: document.documentElement.scrollWidth - innerWidth, left: rect.left, right: rect.right, size: [rect.width, rect.height],
            toggle: [toggle.left >= filters.left - 1, toggle.right <= filters.right + 1], on: getComputedStyle(${star(E3)}.firstChild).fill + getComputedStyle(${star(E3)}).color,
            off: getComputedStyle(unmarked.firstChild).fill + getComputedStyle(unmarked).color, background: getComputedStyle(document.body).backgroundColor }
        })()`)
        const label = `${state || "saved"} ${width}px ${theme}`
        assert.equal(layout.overflow, 0, label + " overflow")
        assert.ok(layout.left >= 0 && layout.right <= width, label + " star inside the screen")
        assert.ok(layout.size[0] >= (width <= 900 ? 44 : 32) && layout.size[1] >= (width <= 900 ? 44 : 32), label + " size " + layout.size)
        assert.deepEqual(layout.toggle, [true, true], label + " filter inside its row")
        assert.equal(layout.on === layout.off, Boolean(state), label + " a marked star differs in colour from an unmarked one")
        assert.ok(!layout.on.endsWith(layout.background), label + " star is visible")
        if (process.env.FAVOURITE_PICTURES) {
          const { data } = await send("Page.captureScreenshot", { format: "png" })
          await writeFile(`${process.env.FAVOURITE_PICTURES}/${[state || "saved", width, theme].join("-")}.png`, Buffer.from(data, "base64"))
        }
      }
    }
  }
  await send("Emulation.setScrollbarsHidden", { hidden: false })
  await scheme("light")
  await resize(1440, 900)
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkFavourites(await open()) })
}
