import assert from "node:assert/strict"
import { writeFile } from "node:fs/promises"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

// Runs in a tab of the console check. Run on its own: node scripts/check-customer-tags.mjs
// Set CUSTOMER_TAG_PICTURES to a folder to keep a picture of every width and theme.
// The preview has 125 customers. Every third one has the tags Gold and Vienna, every third one Gold, every third none.
export async function checkCustomerTags({ visit, resize, evaluate, wait, send, scheme }) {
  const rows = 'document.querySelectorAll("tbody tr")'
  const text = (selector, value) => evaluate(`(() => {
    const field = document.querySelector(${JSON.stringify(selector)})
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field), "value").set.call(field, ${JSON.stringify(value)})
    field.dispatchEvent(new Event("input", { bubbles: true }))
  })()`)
  const pressed = button => evaluate(`${button}.click()`)
  const find = (selector, label) => `[...document.querySelectorAll(${JSON.stringify(selector)})].find(e => e.innerText.trim() === ${JSON.stringify(label)} || e.getAttribute("aria-label") === ${JSON.stringify(label)})`
  const key = async (name, code) => {
    for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key: name, windowsVirtualKeyCode: code, text: name === "Enter" && type === "keyDown" ? "\r" : "" })
  }
  const type = async value => {
    await evaluate('document.querySelector("dialog[open] form input").focus()')
    await send("Input.insertText", { text: value })
  }
  const shot = async name => {
    if (process.env.CUSTOMER_TAG_PICTURES) await writeFile(`${process.env.CUSTOMER_TAG_PICTURES}/${name}.png`, Buffer.from((await send("Page.captureScreenshot", { format: "png" })).data, "base64"))
  }
  const calls = 'performance.getEntriesByType("mark").map(e => e.name).filter(n => n.includes("/customers/page?"))'
  const query = async () => new URL((await evaluate(calls)).at(-1), "http://preview.invalid").searchParams
  const overflow = label => evaluate("document.documentElement.scrollWidth - innerWidth").then(value => assert.equal(value, 0, label + " has no sideways scroll"))
  const menu = async () => {
    await evaluate('{ const d = document.querySelector("details:has(fieldset)"); if (!d.open) d.querySelector("summary").click() }')
    await wait('document.querySelector("details[open] fieldset")')
  }
  const tag = name => `[...document.querySelectorAll("details fieldset label")].find(l => l.innerText.trim() === ${JSON.stringify(name)}).querySelector("input")`
  const chips = () => evaluate('[...document.querySelectorAll("button[aria-label^=\'Remove filter\']")].map(b => b.innerText)')
  const keep = []
  await send("Emulation.setScrollbarsHidden", { hidden: true })

  for (const [width, theme] of [[1440, "light"], [690, "light"], [390, "light"], [1440, "dark"], [390, "dark"]]) {
    const label = `${width}px ${theme}`
    await scheme(theme)
    await resize(width)
    await visit("customers?state=inventory")
    // Each width starts with the default columns, as the layout is kept per browser.
    await evaluate('Object.keys(localStorage).filter(key => key.startsWith("styrimp:inventory:customers")).forEach(key => localStorage.removeItem(key))')
    await visit("customers?state=inventory")
    await wait(rows + ".length === 50")
    await overflow(label + " list")
    // The column is in the Columns drawer and not in the table until someone adds it.
    assert.equal(await evaluate('document.querySelector("thead").innerText.includes("Tags")'), false)
    await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText.startsWith("Columns")).click()')
    await wait('document.querySelector("dialog[open] select[aria-label=\'Add column\']")')
    assert.ok(await evaluate('[...document.querySelectorAll("select[aria-label=\'Add column\'] option")].some(o => o.innerText === "Tags")'))
    await evaluate(`(() => {
      const field = document.querySelector('select[aria-label="Add column"]')
      Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field), "value").set.call(field, "tags")
      field.dispatchEvent(new Event("change", { bubbles: true }))
    })()`)
    await wait('document.querySelector("dialog[open] [aria-label=\'Remove Tags\']")')
    await evaluate(find("dialog[open] footer button", "Apply") + ".click()")
    await wait('!document.querySelector("dialog[open]")')
    // At a narrow width a column without room follows the name, with its label.
    const tagsOf = row => evaluate(`[...${rows}[${row}].querySelectorAll("ul[aria-label=Tags] li")].map(li => li.innerText)`)
    assert.deepEqual(await tagsOf(0), ["Gold", "Vienna"])
    assert.deepEqual(await tagsOf(1), ["Gold"])
    assert.deepEqual(await tagsOf(2), [])
    await overflow(label + " tags column")
    await shot(`list-${width}-${theme}`)

    // The search finds tags.
    await text('input[aria-label="Search customers"]', "vienna")
    await wait(rows + ".length === 42")
    await text('input[aria-label="Search customers"]', "")
    await wait(rows + ".length === 50")

    // The filter: several tags match any of them, "No tags" adds the customers without tags, every choice is a removable label.
    await menu()
    assert.ok(await evaluate('document.querySelector("details fieldset legend").innerText === "Tag"'))
    assert.deepEqual(await evaluate('[...document.querySelectorAll("details fieldset label")].map(l => l.innerText.trim())'), ["No tags", "Gold", "Vienna"])
    await shot(`filter-${width}-${theme}`)
    await pressed(tag("Vienna"))
    await wait(rows + ".length === 42")
    assert.ok(await evaluate('document.querySelector("details").open'), "the menu stays open while tags are chosen")
    assert.deepEqual(await chips(), ["Tag: Vienna"])
    assert.equal((await query()).get("tags"), '["Vienna"]')
    await pressed(tag("No tags"))
    await wait(`document.body.innerText.includes("Export all matching (83)")`)
    assert.equal((await query()).get("untagged"), "true")
    await pressed(tag("Gold"))
    await wait(`document.body.innerText.includes("Export all matching (125)")`)
    assert.deepEqual((await chips()).sort(), ["No tags", "Tag: Gold", "Tag: Vienna"])
    await pressed(tag("No tags"))
    await pressed(tag("Gold"))
    await wait(rows + ".length === 42")
    await evaluate('document.querySelector("details").open = false')
    await pressed(`${find("button", "Remove filter Tag: Vienna")}`)
    await wait(rows + ".length === 50")
    assert.deepEqual(await chips(), [])
    assert.equal((await query()).has("tags"), false)
    // The same choice is kept like the other filters: Clear filters removes it.
    await menu()
    await pressed(tag("Gold"))
    await wait(`document.body.innerText.includes("Export all matching (84)")`)
    await pressed(find("button", "Clear filters"))
    await wait(rows + ".length === 50")
    assert.deepEqual(await chips(), [])
    await overflow(label + " filter")

    // The export holds the chosen columns, the tags and only the customers that match.
    await menu()
    await pressed(tag("Vienna"))
    await wait(rows + ".length === 42")
    await evaluate('document.querySelector("details").open = false')
    await evaluate(`window.exports = []
      const click = HTMLAnchorElement.prototype.click
      HTMLAnchorElement.prototype.click = function () {
        if (!this.download) return click.call(this)
        fetch(this.href).then(response => response.text()).then(csv => window.exports.push([this.download, csv]))
      }`)
    await wait(find("button", "Export all matching (42)"))
    await pressed(find("button", "Export all matching (42)"))
    await wait("window.exports.length === 1")
    const [file, csv] = await evaluate("window.exports[0]")
    assert.equal(file, "customers.csv")
    const lines = csv.split("\n")
    assert.equal(lines[0], '"Customer","Status","Devices","Portal access","Tags"')
    assert.equal(lines.length, 43)
    assert.ok(lines.slice(1).every(line => line.endsWith('"Gold; Vienna"')))
    await pressed(find("button", "Clear filters"))
    await wait(rows + ".length === 50")

    // Editing: keyboard only. Gold is on the customer already, a new tag is added with Enter, a tag in use is offered, and the list is saved once.
    await evaluate(`${rows}[0].querySelector("[aria-haspopup=dialog]").focus()`)
    await key("Enter", 13)
    await wait('document.querySelector("dialog[open]")')
    await wait(find("dialog[open] button", "Edit tags"))
    assert.deepEqual(await evaluate('[...document.querySelectorAll("dialog[open] ul[aria-label=Tags] li")].map(li => li.innerText)'), ["Gold", "Vienna"])
    await evaluate(find("dialog[open] button", "Edit tags") + ".focus()")
    await key("Enter", 13)
    await wait('document.querySelector("dialog[open] form")')
    await type("gold")
    await key("Enter", 13)
    await wait('document.querySelector("dialog[open] [role=alert]")?.innerText.includes("already on this customer")')
    await text("dialog[open] form input", "")
    await type("  Key   account ")
    await key("Enter", 13)
    await wait('document.querySelector("dialog[open] ul[aria-label=\'Tags on this customer\']").innerText.includes("Key account")')
    await type("=1+1")
    await key("Enter", 13)
    await wait('document.querySelector("dialog[open] ul[aria-label=\'Tags on this customer\']").innerText.includes("=1+1")')
    await type("x".repeat(33))
    await key("Enter", 13)
    assert.equal(await evaluate('document.querySelector("dialog[open] [role=alert]")?.innerText ?? ""').then(value => value.length > 0), true)
    await text("dialog[open] form input", "")
    assert.equal(await evaluate('document.querySelector("dialog[open] form").innerText.includes("4 of 10 tags")'), true)
    await shot(`edit-${width}-${theme}`)
    await pressed(find("dialog[open] button", "Remove tag Vienna"))
    await wait('!document.querySelector("dialog[open] ul[aria-label=\'Tags on this customer\']").innerText.includes("Vienna")')
    await pressed(find("dialog[open] button", "Save tags"))
    await wait('document.querySelector("dialog[open]").innerText.includes("Tags saved.")')
    assert.deepEqual(await evaluate('[...document.querySelectorAll("dialog[open] ul[aria-label=Tags] li")].map(li => li.innerText)'), ["=1+1", "Gold", "Key account"])
    assert.deepEqual(await tagsOf(0), ["=1+1", "Gold", "Key account"])
    await evaluate(find("dialog[open] footer button", "Close") + ".click()")
    await wait('!document.querySelector("dialog[open]")')
    assert.equal(await evaluate(`document.activeElement === ${rows}[0].querySelector("[aria-haspopup=dialog]")`), true, "focus returns to the row")
    // Gold is still on other customers. Vienna is on 41 of them. Both stay in the filter menu.
    await menu()
    assert.deepEqual(await evaluate('[...document.querySelectorAll("details fieldset label")].map(l => l.innerText.trim())'), ["No tags", "=1+1", "Gold", "Key account", "Vienna"])
    await evaluate('document.querySelector("details").open = false')
    // The export guards a formula in a tag.
    await text('input[aria-label="Search customers"]', "=1+1")
    await wait(rows + ".length === 1")
    await evaluate("window.exports = []")
    await pressed(find("button", "Export all matching (1)"))
    await wait("window.exports.length === 1")
    assert.ok((await evaluate("window.exports[0][1]")).includes(`"'=1+1; Gold; Key account"`))
    await text('input[aria-label="Search customers"]', "")
    await wait(rows + ".length === 50")
    // Removing the last use of a tag takes it out of the suggestions and out of the filter menu.
    await evaluate(`${rows}[0].querySelector("[aria-haspopup=dialog]").click()`)
    await pressed(find("dialog[open] button", "Edit tags"))
    await pressed(find("dialog[open] button", "Remove tag =1+1"))
    await pressed(find("dialog[open] button", "Remove tag Key account"))
    await pressed(find("dialog[open] button", "Save tags"))
    await wait('document.querySelector("dialog[open]").innerText.includes("Tags saved.")')
    await evaluate(find("dialog[open] footer button", "Close") + ".click()")
    await menu()
    assert.deepEqual(await evaluate('[...document.querySelectorAll("details fieldset label")].map(l => l.innerText.trim())'), ["No tags", "Gold", "Vienna"])
    await evaluate('document.querySelector("details").open = false')
    // Cancel keeps nothing.
    await evaluate(`${rows}[1].querySelector("[aria-haspopup=dialog]").click()`)
    await pressed(find("dialog[open] button", "Edit tags"))
    await pressed(find("dialog[open] button", "Remove tag Gold"))
    await pressed(find("dialog[open] button", "Cancel"))
    assert.deepEqual(await evaluate('[...document.querySelectorAll("dialog[open] ul[aria-label=Tags] li")].map(li => li.innerText)'), ["Gold"])
    await evaluate(find("dialog[open] footer button", "Close") + ".click()")
    await wait('!document.querySelector("dialog[open]")')
    const focus = await evaluate(`(() => {
      document.querySelector("tbody [aria-haspopup=dialog]").click()
      return true
    })()`)
    assert.ok(focus)
    await wait(find("dialog[open] button", "Edit tags"))
    await evaluate(find("dialog[open] button", "Edit tags") + ".focus()")
    const outline = await evaluate(`(() => { const s = getComputedStyle(document.activeElement); return s.outlineStyle === "solid" && parseFloat(s.outlineWidth) >= 2 })()`)
    assert.ok(outline, label + " visible keyboard focus")
    await shot(`drawer-${width}-${theme}`)
    const drawer = await evaluate('(() => { const r = document.querySelector("dialog[open]").getBoundingClientRect(); return [r.width, document.documentElement.clientWidth] })()')
    if (width <= 460) assert.ok(drawer[0] >= drawer[1] - 16, label + " the drawer fits the narrow screen")
    await evaluate(find("dialog[open] footer button", "Close") + ".click()")
    keep.push(label)
    console.log("Checked customer tags", label)
  }

  // A change that someone else made first is refused and says what to do.
  await scheme("light")
  await resize(1440)
  await visit("customers?state=stale")
  await wait(rows + ".length > 0")
  await evaluate('document.querySelector("tbody [aria-haspopup=dialog]").click()')
  await pressed(find("dialog[open] button", "Edit tags"))
  await type("Another")
  await key("Enter", 13)
  await pressed(find("dialog[open] button", "Save tags"))
  await wait('document.querySelector("dialog[open] [role=alert]")?.innerText.includes("This customer now has Gold, Someone else")')
  assert.ok(await evaluate('document.querySelector("dialog[open] form").innerText.includes("Another")'), "the draft is kept")
  // Cancel shows what the customer has now, not what the page had loaded.
  await pressed(find("dialog[open] button", "Cancel"))
  await wait('!document.querySelector("dialog[open] form") && document.querySelector("dialog[open]").innerText.includes("Someone else")')
  await send("Emulation.setScrollbarsHidden", { hidden: false })
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkCustomerTags(await open()) })
}
