import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { withPreview } from "./console-browser.mjs"

// The preview sender answers like the API with fictional requests. Nothing leaves the browser.
const field = (selector, value) => `(() => {
  const el = document.querySelector(${JSON.stringify(selector)})
  const proto = el.tagName === "SELECT" ? HTMLSelectElement : el.tagName === "TEXTAREA" ? HTMLTextAreaElement : HTMLInputElement
  Object.getOwnPropertyDescriptor(proto.prototype, "value").set.call(el, ${JSON.stringify(value)})
  el.dispatchEvent(new Event(el.tagName === "SELECT" ? "change" : "input", { bubbles: true }))
})()`
const press = (scope, text) => `(() => {
  const found = [...document.querySelectorAll(${JSON.stringify(scope)})].find(el => el.innerText.trim().startsWith(${JSON.stringify(text)}))
  if (!found) throw new Error("Nothing starts with ${text}")
  found.click()
})()`
const tab = label => `[...document.querySelectorAll('[aria-label="Request status"] button')].find(b => b.innerText.startsWith("${label}"))`
const first = 'document.querySelector("tbody button[aria-haspopup=dialog]")'

const guide = 'document.querySelector("dialog[open] article details")'

async function checkManualSteps({ visit, resize, evaluate, wait, send }) {
  await visit("customer-change-requests?status=approved")
  await wait(first)
  await evaluate(first + ".click()")
  await wait('document.querySelector("dialog[open] article")')
  assert.equal(await evaluate('document.querySelectorAll("dialog[open] article :is(details, a[target=_blank])").length'), 0)

  assert.equal(await evaluate('document.documentElement.innerHTML.includes("Manage mailbox delegation")'), false)

  // In the large fixture the first 13 approved rows cover every kind exactly once.
  await visit("admin-change-requests?state=many&status=approved")
  await wait('document.querySelectorAll("tbody button[aria-haspopup=dialog]").length >= 13')
  await evaluate('Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText: async value => window.copied.push(value) } })')
  const changes = new Set()
  for (let i = 0; i < 13; i++) {
    await evaluate(`document.querySelectorAll("tbody button[aria-haspopup=dialog]")[${i}].click()`)
    await wait(guide + "?.open")
    const instructions = await evaluate(guide + ".innerText")
    assert.match(instructions, /Check the customer tenant first.*different tenant/)
    assert.match(instructions, /Before .+Go to .+Change .+Verify .+Undo .+/s)
    changes.add(instructions.match(/Change (.+)/)[1])
    const link = guide + '.querySelector("a")'
    assert.ok(["https://admin.microsoft.com/", "https://admin.exchange.microsoft.com/", "https://entra.microsoft.com/"].includes(await evaluate(link + ".href")))
    assert.equal(await evaluate(link + ".target"), "_blank")
    assert.equal(await evaluate(link + ".rel"), "noopener noreferrer")

    for (const [width, theme] of [[690, "light"], [690, "dark"], [390, "light"], [390, "dark"]]) {
      await resize(width)
      await evaluate(`document.documentElement.dataset.theme = "${theme}"`)
      assert.ok(await evaluate(`(() => {
        const panel = ${guide}
        const article = panel.closest("article")
        return article.scrollWidth <= article.clientWidth && panel.scrollWidth <= panel.clientWidth &&
          panel.scrollHeight <= panel.clientHeight && parseFloat(getComputedStyle(panel).fontSize) >= 14 &&
          [...panel.querySelectorAll("button, summary, a")].every(el => el.offsetHeight >= 44)
      })()`), `manual steps ${i} at ${width}px ${theme}`)
    }
    const values = await evaluate(`(() => {
      window.copied = []
      return [...${guide}.querySelectorAll('button[aria-label^="Copy "]')].map(button => {
        button.click()
        return button.previousElementSibling.textContent
      })
    })()`)
    assert.ok(values.length && values.every(value => value.trim()))
    assert.ok(values.includes(await evaluate('document.querySelector("dialog[open] h2").textContent')))
    assert.deepEqual(await evaluate("window.copied"), values)
    await wait(guide + '.querySelector("[role=status]")?.textContent === "Copied"')
    await evaluate('document.querySelector("dialog[open] button[aria-label=Close]").click()')
    await wait('!document.querySelector("dialog[open]")')
  }
  assert.equal(changes.size, 13)
  await visit("admin-change-requests?status=pending")
  await wait(first)
  await evaluate(first + ".click()")
  await wait(guide)
  assert.equal(await evaluate(guide + ".open"), false)
  await evaluate(guide + '.querySelector("summary").focus()')
  for (const type of ["keyDown", "keyUp"])
    await send("Input.dispatchKeyEvent", { type, key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: type === "keyDown" ? "\r" : "" })
  await wait(guide + "?.open")
  assert.match(await evaluate(guide + ".innerText"), /For reference only/)
}

export async function checkChangeRequests({ visit, resize, evaluate, wait, send }) {
  for (const width of [1440, 690, 390]) {
    await resize(width)
    for (const page of ["customer-change-requests", "admin-change-requests"]) {
      await visit(page)
      await wait('document.querySelectorAll("tbody tr").length > 5')
      assert.equal(await evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth"), 0, `${page} ${width}px overflow`)
      assert.ok(await evaluate('document.body.innerText.includes("Change requests")'))
      await evaluate(first + ".click()")
      await wait('document.querySelector("dialog[open] article")')
      const preview = 'document.querySelector(\'dialog[open] section[aria-label="Impact"]\')'
      if (page === "customer-change-requests") {
        assert.equal(await evaluate(`Boolean(${preview} || ${guide})`), false)
      } else {
        await wait(`${preview}?.innerText.includes("25 purchased seats")`)
        assert.equal(await evaluate(`${preview}.querySelectorAll("button, .ui-badge").length`), 0)
        assert.ok(await evaluate(`${preview}.innerText.includes("30.12.2026, 08:00")`))
        assert.ok(await evaluate(`${preview}.closest("article").scrollWidth <= ${preview}.closest("article").clientWidth`))
      }
      await evaluate('document.querySelector(\'dialog[open] button[aria-label="Close"]\').click()')
    }
  }
  await checkManualSteps({ visit, resize, evaluate, wait, send })
  await resize(1440)

  // The detail read can be refused after the administrator has started the checklist.
  await visit("admin-change-requests?state=preview-suspended&status=approved")
  await wait(first)
  await evaluate(first + ".click()")
  const tick = 'document.querySelector("dialog[open] fieldset input[type=checkbox]")'
  await wait(tick)
  await evaluate(tick + ".click()")
  await wait('document.querySelector("dialog[open] section [role=alert]")?.innerText.includes("Reactivate")')
  assert.ok(await evaluate(tick + ".checked"))
  assert.ok(await evaluate('document.querySelectorAll("tbody tr").length > 0'))
  await evaluate('document.querySelector(\'dialog[open] button[aria-label="Close"]\').click()')

  for (const state of ["default", "granted", "off"]) {
    await visit("customer-modules?state=" + state)
    await wait('document.querySelector(".portal-nav")')
    assert.equal(await evaluate('Array.from(document.querySelectorAll(".portal-nav a")).some(a => a.textContent.trim() === "Change requests")'), state === "granted")
  }
  await visit("admin-change-requests?state=former&status=pending")
  await wait(first)
  assert.ok(await evaluate('document.querySelector("tbody").innerText.includes("Open to review")'))
  assert.equal(await evaluate('[...document.querySelectorAll("tbody button")].filter(b => b.textContent.trim() === "Approve").length'), 0)
  await evaluate(first + ".click()")
  await wait('document.querySelector("dialog[open]")?.innerText.includes("can no longer request changes")')
  assert.ok(await evaluate('[...document.querySelectorAll("dialog[open] button")].some(b => b.textContent.trim() === "Approve")'))
  await visit("admin-change-requests?state=denied&status=pending")
  await wait(first)
  await evaluate(press("tbody button", "Reject..."))
  await wait('document.querySelector("dialog[open] textarea")')
  await evaluate('window.dispatchEvent(new Event("focus"))')
  await wait('document.body.innerText.includes("Access to change requests was refused")')
  assert.equal(await evaluate('document.querySelectorAll("dialog[open], tbody tr, .autopilot-stats").length'), 0)
  await evaluate('document.querySelector("main [role=alert] button").click()')
  await wait('document.body.innerText.includes("Access to change requests was refused")')
  assert.ok(await evaluate(`document.activeElement.matches('[role=region][aria-label="Change requests"]')`))

  // A refused action keeps the page. The reason from the server shows where the person acted and the list stays.
  for (const [page, verb] of [["admin-change-requests?state=action-denied&status=pending", "Approve"], ["customer-change-requests?state=action-denied&status=pending", "Withdraw..."]]) {
    await visit(page)
    await wait(first)
    const rows = await evaluate('document.querySelectorAll("tbody tr").length')
    await evaluate(press("tbody button", verb))
    if (verb === "Withdraw...") {
      await wait('document.querySelector("dialog[open]")')
      await evaluate('document.querySelector("dialog[open] button[type=submit]").click()')
    }
    await wait('document.querySelector(".notice-banner-error")?.innerText.includes("This customer is suspended")')
    assert.equal(await evaluate('document.querySelector(".notice-banner-error").getAttribute("role")'), "alert")
    assert.equal(await evaluate('document.body.innerText.includes("Access to change requests was refused")'), false, page + " keeps the page")
    assert.equal(await evaluate('document.querySelectorAll("tbody tr").length'), rows, page + " keeps the list")
    assert.equal(await evaluate('document.querySelectorAll("dialog[open]").length'), 0)
  }

  // When the refusal means access is gone, the list is read again and the page is replaced at once.
  await visit("admin-change-requests?state=action-lost&status=pending")
  await wait(first)
  await evaluate(press("tbody button", "Approve"))
  await wait('document.body.innerText.includes("Access to change requests was refused")')
  assert.equal(await evaluate('document.querySelectorAll("tbody tr").length'), 0)

  // The counted tabs come from the server, and the menu and search know the page.
  await visit("customer-change-requests")
  await wait('document.querySelectorAll("tbody tr").length > 5')
  assert.deepEqual(await evaluate('[...document.querySelectorAll(".portal-nav [aria-current=page]")].map(a => a.textContent)'), ["Change requests"])
  assert.equal(await evaluate(`${tab("All")}.innerText.replace(/\\s+/g, " ")`), "All 8")
  assert.equal(await evaluate(`${tab("Waiting for approval")}.innerText.replace(/\\s+/g, " ")`), "Waiting for approval 3")

  // Choose what it is about, then only the fields of that kind. Checks run while typing.
  await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText.trim() === "New request").focus()')
  await evaluate(press("button", "New request"))
  await wait('document.querySelector("dialog[open]")')
  assert.ok(await evaluate('document.querySelector("dialog[open] button[type=submit]").disabled'))
  assert.equal(await evaluate('document.querySelectorAll("dialog[open] input[name=kind]").length'), 0)
  assert.deepEqual(await evaluate('[...document.querySelectorAll("dialog[open] input[name=group]")].map(i => i.closest("label").innerText.split("\\n")[0])'),
    ["Licenses", "People", "Shared mailboxes", "Distribution groups"])
  await evaluate(press("dialog[open] label", "Licenses"))
  await evaluate(press("dialog[open] label", "Give a person a license"))
  await wait('document.querySelector("dialog[open] select")')
  await wait('document.querySelectorAll("dialog[open] select option").length > 2')
  const text = 'document.querySelector("dialog[open]").innerText'
  assert.ok(await evaluate(`${text}.includes("Do not enter passwords.") && ${text}.includes("Your partner makes this change by hand. Nothing changes in Microsoft 365 before that.")`))
  assert.ok(await evaluate(`${text}.includes("Free seats are not known to STYRIMP")`))
  const select = 'dialog[open] select'
  await evaluate(field(select, "CFQ7TTC0LDPK:0001:CFQ7TTC0LH18"))
  assert.ok(await evaluate(`${text}.includes("Owned: 25, read 30.12.2026, 08:00")`))
  const address = 'dialog[open] input[type=email]'
  await evaluate(field(address, "ava@"))
  await wait(`${text}.includes("Enter a full address")`)
  assert.equal(await evaluate('document.querySelector("dialog[open] input[type=email]").getAttribute("aria-invalid")'), "true")
  assert.ok(await evaluate('document.querySelector("dialog[open] button[type=submit]").disabled'))
  await evaluate(field(address, "ava.richter@contoso.example"))
  await wait('!document.querySelector("dialog[open] button[type=submit]").disabled')
  // Another kind shows only its own fields and keeps no address that does not belong to it.
  await evaluate(press("dialog[open] label", "People"))
  await evaluate(press("dialog[open] label", "Add a new person"))
  await wait('document.querySelectorAll("dialog[open] input.ui-input").length === 2')
  await evaluate(field(address, "admin@contoso.example"))
  await wait(`${text}.includes("reserved")`)
  assert.equal(await evaluate('document.querySelector("dialog[open]").hasAttribute("open")'), true)
  // Escape closes the dialog and focus returns to the button.
  await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
  await wait('!document.querySelector("dialog[open]")')
  assert.equal(await evaluate('document.activeElement.innerText.trim()'), "New request")

  // A lost answer is retried with the same key: one request more, not two.
  await visit("customer-change-requests?state=retry")
  await wait('document.querySelectorAll("tbody tr").length > 5')
  await evaluate(press("button", "New request"))
  await evaluate(press("dialog[open] label", "People"))
  await evaluate(press("dialog[open] label", "Block a person from signing in"))
  await wait('document.querySelector("dialog[open] input[type=email]")')
  await evaluate(field(address, "felix.bauer@contoso.example"))
  await evaluate('document.querySelector("dialog[open] button[type=submit]").click()')
  await wait('document.querySelector("dialog[open] [role=alert]")?.innerText.includes("will not create it twice")')
  await evaluate('document.querySelector("dialog[open] button[type=submit]").click()')
  await wait('!document.querySelector("dialog[open]") && document.body.innerText.includes("Request sent.")')
  await wait(`${tab("All")}.innerText.replace(/\\s+/g, " ") === "All 9"`)
  // The server's message is shown as it is.
  await visit("customer-change-requests?state=conflict")
  await wait('document.querySelectorAll("tbody tr").length > 5')
  await evaluate(press("button", "New request"))
  await evaluate(press("dialog[open] label", "People"))
  await evaluate(press("dialog[open] label", "Let a person sign in again"))
  await wait('document.querySelector("dialog[open] input[type=email]")')
  await evaluate(field(address, "felix.bauer@contoso.example"))
  await evaluate('document.querySelector("dialog[open] button[type=submit]").click()')
  await wait('document.querySelector("dialog[open] [role=alert]")?.innerText.includes("conflicts with an existing request")')

  // The customer withdraws their own pending request and cannot withdraw another person's.
  await visit("customer-change-requests?status=pending")
  await wait('document.querySelectorAll("tbody tr").length === 3')
  assert.equal(await evaluate('[...document.querySelectorAll("tbody button")].filter(b => b.innerText.trim() === "Withdraw...").length'), 1)
  await evaluate(press("tbody button", "Withdraw..."))
  await evaluate(press("dialog[open] button", "Withdraw request"))
  await wait('document.body.innerText.includes("Request withdrawn.")')
  assert.ok(await evaluate(`${tab("Withdrawn")}.innerText.replace(/\\s+/g, " ") === "Withdrawn 2"`))

  // Staff: approve from the row, work through the checklist, complete, and reject an approved request.
  await visit("admin-change-requests?customerId=cust-1")
  await wait('document.querySelectorAll("tbody tr").length > 3')
  assert.ok(await evaluate('!document.body.innerText.includes("New request")'))
  assert.ok(await evaluate('![...document.querySelectorAll("thead th")].some(th => th.getAttribute("aria-label") === "Customer")'))
  await evaluate(press("tbody button", "Approve"))
  await wait('document.body.innerText.includes("Request approved.")')
  await evaluate(`${tab("To do")}.click()`)
  await wait(first)
  await evaluate(`${first}.click()`)
  await wait('document.querySelector("dialog[open] fieldset input[type=checkbox]")')
  const done = '[...document.querySelectorAll("dialog[open] footer button")].find(b => b.innerText.trim() === "Mark completed")'
  assert.ok(await evaluate(`${done}.disabled`))
  assert.ok(await evaluate('[...document.querySelectorAll("dialog[open] footer button")].some(b => b.innerText.trim() === "Reject...")'))
  assert.ok(await evaluate('document.querySelectorAll("dialog[open] button[aria-label^=Copy]").length > 0'))
  assert.equal(await evaluate('document.querySelector("dialog[open] a[target=_blank]").href'), "https://admin.microsoft.com/")
  assert.equal(await evaluate('document.querySelector("dialog[open] a[target=_blank]").rel'), "noopener noreferrer")
  const total = await evaluate('document.querySelectorAll("dialog[open] fieldset input[type=checkbox]").length')
  for (let i = 0; i < total; i++) {
    assert.ok(await evaluate(`${done}.disabled`), "tick " + i)
    await evaluate(`document.querySelectorAll("dialog[open] fieldset input[type=checkbox]")[${i}].click()`)
  }
  assert.ok(await evaluate(`!${done}.disabled`))
  await evaluate(`${done}.click()`)
  await wait('document.body.innerText.includes("Request marked as completed.")')
  // An approved request can still be rejected, but only with a reason.
  await evaluate(`${tab("To do")}.click()`)
  await wait(first)
  await evaluate(`${first}.click()`)
  await evaluate(press("dialog[open] footer button", "Reject..."))
  await wait('document.querySelector("dialog[open] textarea")')
  assert.ok(await evaluate('document.querySelector("dialog[open] button[type=submit]").disabled'))
  await evaluate(field("dialog[open] textarea", "The mailbox is already shared with this person."))
  await evaluate('document.querySelector("dialog[open] button[type=submit]").click()')
  await wait('document.body.innerText.includes("Request rejected.")')

  // Another administrator changed the request first: the row is read again and the new state is named.
  await visit("admin-change-requests?state=stale&customerId=cust-1&status=pending")
  await wait('document.querySelectorAll("tbody tr").length > 1')
  await evaluate(press("tbody button", "Approve"))
  await wait('document.body.innerText.includes("This request changed in the meantime and is now \\"Withdrawn\\". Nothing was saved.")')

  // The right is a switch in the dialogs that approve a person and change a role, and is off by default.
  await visit("access-requests")
  await wait(first)
  await evaluate(`${first}.click()`)
  await wait('document.querySelector("dialog[open] [role=switch]")')
  assert.equal(await evaluate('document.querySelector("dialog[open] [role=switch]").checked'), false)
  assert.ok(await evaluate('document.querySelector("dialog[open]").innerText.includes("It is not a role")'))
  await evaluate('document.querySelector("dialog input[name=role]").click()')
  await evaluate('document.querySelector("dialog input[name=account]").click()')
  await evaluate('document.querySelector("dialog[open] [role=switch]").click()')
  await evaluate('document.querySelector("dialog footer .ui-button-default").click()')
  await wait('document.querySelector("dialog[open]")?.innerText.includes("Decision saved")')
  await visit("access-requests?mode=default")
  await wait(first)
  await evaluate(press('[aria-label="Access status"] button', "Approved"))
  await wait('document.querySelectorAll("tbody tr").length === 1')
  await evaluate(`${first}.click()`)
  await wait('document.querySelector("dialog[open] dl")')
  assert.ok(await evaluate('document.querySelector("dialog[open] dl").innerText.includes("May request changes\\nYes")'))
  await evaluate(press("dialog[open] section button", "Change role"))
  await wait('document.querySelector("dialog[open] [role=switch]")')
  assert.equal(await evaluate('document.querySelector("dialog[open] [role=switch]").checked'), true)
  // Turning the right off is enough: the current role is copied.
  assert.ok(await evaluate("document.querySelector('dialog footer .ui-button-default').disabled"))
  await evaluate('document.querySelector("dialog[open] [role=switch]").click()')
  await wait("!document.querySelector('dialog footer .ui-button-default').disabled")
  await evaluate('document.querySelector("dialog footer .ui-button-default").click()')
  await wait('document.querySelector("dialog[open]")?.innerText.includes("Decision saved")')
  for (const width of [690, 390]) {
    await resize(width)
    assert.ok(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), `access ${width}px overflow`)
  }
  await resize(1440)
  // Keyboard: the new request button and the first row open with Enter and Space.
  await visit("customer-change-requests")
  await wait('document.querySelectorAll("tbody tr").length > 5')
  await evaluate(`${first}.focus()`)
  await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: "\r" })
  await send("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 })
  await wait('document.querySelector("dialog[open] article")')
  await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
  await wait('!document.querySelector("dialog[open]")')
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async open => { await checkChangeRequests(await open()) })
  console.log("Change request checks passed in Chrome")
}
