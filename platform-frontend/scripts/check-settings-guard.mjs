import assert from "node:assert/strict"
import { writeFileSync } from "node:fs"
import { join } from "node:path"
import { fileURLToPath } from "node:url"
import { setTimeout as delay } from "node:timers/promises"
import { withPreview } from "./console-browser.mjs"

// Answers the settings calls of the forms opened with ?state=live, under the console's own sign-in check.
function fakeConsole() {
  if (!location.search.includes("state=live")) return
  const later = window.setTimeout.bind(window)
  // Status reads come quickly here.
  window.setTimeout = (run, wait, ...rest) => later(run, [1500, 2500, 30000].includes(wait) ? 150 : wait, ...rest)
  const logged = window.logged = []
  for (const level of ["log", "info", "warn", "error", "debug"]) {
    const write = console[level].bind(console)
    console[level] = (...values) => { logged.push(values.map(String).join(" ")); write(...values) }
  }
  const fake = window.fake = {
    answer: "ok", quick: false, reads: 0, posts: [], signedOut: false, release: () => {}, holdRead: false, heldReads: [],
    general: {
      values: { customerHostname: "customers.example.test", externalHostname: "access.example.test", deviceChanges: false, backgroundJobs: true },
      dnsNames: ["console.example.test", "access.example.test", "customers.example.test"], version: "0.4.19",
      consoleAddress: "https://console.example.test", revision: "preview", lastResult: null, pending: false, recovering: false,
    },
    mail: {
      customerEnabled: true, logoPresent: false, brandName: "", brandColor: "", brandFooter: "",
      customerDeliveries: [], enabled: true, configured: true, jobsEnabled: true, passwordPresent: true, nextTestAt: null,
      passwordChangedAt: "2026-12-19T10:00:00Z", recipients: ["orders@example.test", "operations@example.test"],
      host: "smtp.example.test", port: 587, security: "starttls", username: "notifications", from: "notifications@example.test",
      setupMessage: null, lastTest: null, lastDelivery: null,
    },
  }
  if (location.search.includes("pending=1")) fake.general = { ...fake.general, pending: true }
  const json = (body, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } })
  const timeout = AbortSignal.timeout.bind(AbortSignal)
  AbortSignal.timeout = wait => timeout(fake.quick ? 300 : wait)
  const real = window.fetch.bind(window)
  window.fetch = async (input, init) => {
    const url = new URL(input instanceof Request ? input.url : input, document.baseURI)
    const area = /^\/api\/v1\/admin\/(general|notifications|accounting|webhooks)(\/.*)?$/.exec(url.pathname)
    if (!area) return real(input, init)
    const [, name, rest] = area
    if (name === "webhooks") return json({ receivers: [], customers: [], jobsEnabled: true })
    if (rest === "/preview") return json({ subject: "Test message", html: "<p>Test</p>" })
    if (!init?.method || init.method === "GET") {
      fake.reads++
      if (fake.signedOut) return new Response(null, { status: 401 })
      if (fake.holdRead) await new Promise(done => fake.heldReads.push(done))
      return json(name === "general" ? fake.general : fake.mail)
    }
    const body = JSON.parse(init.body)
    fake.posts.push(body)
    if (fake.answer === "held") await new Promise((done, fail) => {
      fake.release = done
      init.signal?.addEventListener("abort", () => fail(init.signal.reason))
    })
    if (fake.answer === "lost") throw new TypeError("Failed to fetch")
    if (fake.answer === "ended") return new Response(null, { status: 401 })
    if (fake.answer === "refused" || (fake.answer === "branding-refused" && rest === "/branding"))
      return json({ message: "The change was refused." }, 409)
    if (name === "accounting") return json({ revision: body.revision + 1 })
    if (name === "general") {
      fake.requested = body.values
      fake.general = { ...fake.general, pending: true }
      return json({ requestId: "request-1" }, 202)
    }
    const values = { ...body }
    delete values.password
    delete values.removePassword
    delete values.brandLogo
    delete values.removeLogo
    delete values.revision
    fake.mail = { ...fake.mail, ...values }
    return json(fake.mail)
  }
}

export async function checkSettingsGuard({ send, evaluate, wait, visit, resize, scheme }) {
  await send("Page.enable")
  const { identifier } = await send("Page.addScriptToEvaluateOnNewDocument", { source: "(" + fakeConsole + ")()" })
  const secret = "synthetic-secret-7Qx"
  const question = `document.querySelector('dialog[role="alertdialog"][open]')`
  const button = (name, root = "document") => `[...${root}.querySelectorAll("button")].find(b => b.textContent.trim() === ${JSON.stringify(name)})`
  const click = async (name, root) => {
    await wait(button(name, root) + " && !" + button(name, root) + ".disabled")
    await evaluate(button(name, root) + ".click()")
  }
  const field = selector => `document.querySelector(${JSON.stringify(selector)})`
  const value = selector => evaluate(field(selector) + ".value")
  async function type(selector, text) {
    await wait(field(selector) + " && !" + field(selector) + ".matches(':disabled')")
    await evaluate(`${field(selector)}.focus(); ${field(selector)}.select()`)
    if (text) await send("Input.insertText", { text })
    else await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Backspace", code: "Backspace", windowsVirtualKeyCode: 8 })
    await wait(field(selector) + ".value === " + JSON.stringify(text))
  }
  // True when the browser would leave without its own warning.
  const free = () => evaluate('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
  const menu = () => evaluate(`document.querySelector('.portal-nav-link[href*="admin-overview"]').click()`)
  const left = () => wait('location.pathname.endsWith("/admin-overview") && document.readyState === "complete"')
  const ask = async () => {
    await wait(question)
    assert.equal(await evaluate(question + '.querySelector("h3").textContent'), "Discard the details?")
    assert.equal(await evaluate("document.activeElement.textContent"), "Keep editing")
  }
  const keep = async () => {
    await ask()
    await click("Keep editing", question)
    await wait("!" + question)
  }
  const discard = async () => {
    await ask()
    await click("Discard details", question)
  }
  const escape = () => send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })
  const clean = async () => {
    await wait('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
    await menu()
    await left()
  }
  async function sizes(name) {
    for (const theme of ["light", "dark"]) {
      await scheme(theme)
      await evaluate(`document.documentElement.dataset.theme = "${theme}"`)
      for (const width of [390, 690, 1440]) {
        await resize(width)
        await delay(150)
        await menu()
        await ask()
        assert.ok(await evaluate(`(() => {
          const box = ${question}, style = getComputedStyle(box), r = box.getBoundingClientRect()
          return r.left >= 0 && r.right <= innerWidth && box.scrollWidth <= box.clientWidth + 1 && box.scrollHeight <= box.clientHeight + 1
            && document.documentElement.scrollWidth <= document.documentElement.clientWidth && style.color !== style.backgroundColor
            && getComputedStyle(box.querySelector("p")).marginTop === "12px"
        })()`), name + " " + theme + " " + width)
        if (process.env.SETTINGS_GUARD_SCREENSHOTS) {
          const { data } = await send("Page.captureScreenshot")
          writeFileSync(join(process.env.SETTINGS_GUARD_SCREENSHOTS, `${name}-${theme}-${width}.png`), Buffer.from(data, "base64"))
        }
        await click("Keep editing", question)
        await wait("!" + question)
      }
    }
    await resize(1440)
    await scheme("light")
    await evaluate('document.documentElement.dataset.theme = "light"')
  }
  // A notice added to a form fits each width in both themes.
  async function fits(name, box) {
    for (const theme of ["light", "dark"]) {
      await scheme(theme)
      await evaluate(`document.documentElement.dataset.theme = "${theme}"`)
      for (const width of [390, 690, 1440]) {
        await resize(width)
        await delay(150)
        await evaluate(box + '.scrollIntoView({ block: "center" })')
        assert.ok(await evaluate(`(() => {
          const box = ${box}, r = box.getBoundingClientRect()
          return r.width > 0 && r.left >= 0 && r.right <= innerWidth && box.scrollWidth <= box.clientWidth + 1
            && box.scrollHeight <= box.clientHeight + 1 && document.documentElement.scrollWidth <= document.documentElement.clientWidth
        })()`), name + " " + theme + " " + width)
        if (process.env.SETTINGS_GUARD_SCREENSHOTS) {
          const { data } = await send("Page.captureScreenshot")
          writeFileSync(join(process.env.SETTINGS_GUARD_SCREENSHOTS, `${name}-${theme}-${width}.png`), Buffer.from(data, "base64"))
        }
      }
    }
    await resize(1440)
    await scheme("light")
    await evaluate('document.documentElement.dataset.theme = "light"')
  }
  const noSecret = async () => assert.ok(!(await evaluate(
    "JSON.stringify([{ ...localStorage }, { ...sessionStorage }, location.href, document.cookie, window.logged ?? []])")).includes(secret),
    "a typed secret stays in its field")
  const endSession = async () => {
    await wait('document.querySelector("dialog.session-ended[open]")')
    await click("Stay on this page", 'document.querySelector("dialog.session-ended")')
  }
  const live = async page => {
    await visit(page + "?state=live")
    await resize(1440)
  }

  // General settings
  const host = "input[aria-describedby=host-hint]"
  const toggle = 'input[aria-label="Background jobs"]'
  const saveGeneral = async () => {
    await click("Save settings")
    await click("Apply settings")
  }
  const finish = state => evaluate(`window.fake.general = { ...window.fake.general, pending: false, revision: "next",
    values: ${state === "applied"} ? window.fake.requested : window.fake.general.values,
    lastResult: { requestId: "request-1", state: "${state}" } }`)
  await resize(1440)
  await live("general")
  assert.ok(await free())
  await type(host, "proxy.example.test")
  assert.equal(await free(), false)
  await sizes("general")
  await wait(`document.activeElement === ${field(host)}`)
  await menu()
  await ask()
  await escape()
  await wait("!" + question)
  assert.equal(await value(host), "proxy.example.test")
  await type(host, "access.example.test")
  await evaluate(field(toggle) + ".click()")
  assert.equal(await free(), false)
  await evaluate(field(toggle) + ".click()")
  await clean()

  await live("general")
  await type(host, "proxy.example.test")
  await menu()
  await discard()
  await left()

  await live("general")
  await type(host, "proxy.example.test")
  await evaluate('window.fake.answer = "refused"')
  await saveGeneral()
  await wait('document.body.innerText.includes("The change was refused.")')
  assert.equal(await value(host), "proxy.example.test")
  await menu()
  await keep()
  await evaluate('window.fake.answer = "held"')
  await saveGeneral()
  await wait("window.fake.posts.length === 2")
  assert.equal(await free(), false, "the browser warns while the request runs")
  await evaluate('window.fake.release(); window.fake.answer = "ok"')
  await wait('document.body.innerText.includes("Applying settings")')
  await delay(100)
  assert.ok(await free(), "no warning while the host applies the change")
  await finish("customerDns")
  await wait('document.body.innerText.includes("The customer host name did not resolve")')
  assert.equal(await value(host), "proxy.example.test")
  assert.equal(await free(), false)
  await menu()
  await keep()
  await saveGeneral()
  await wait("window.fake.posts.length === 3")
  await finish("applied")
  await wait('document.body.innerText.includes("General settings saved.")')
  assert.equal(await value(host), "proxy.example.test")
  await clean()

  await live("general")
  await type(host, "proxy.example.test")
  await evaluate('window.fake.answer = "ended"')
  await saveGeneral()
  await endSession()
  await delay(200)
  assert.equal(await value(host), "proxy.example.test", "an ended session keeps the input")
  assert.equal(await free(), false)
  assert.ok(!await evaluate('document.body.innerText.includes("Applying settings")'))

  // Signing out drops the input without a question.
  await evaluate('document.querySelector(".portal-signout-button").click()')
  await wait(field(host) + '.value === "access.example.test"')
  assert.ok(await free())

  // Notifications and email branding
  const smtp = 'input[placeholder="smtp.example.test"]'
  const footer = 'input[placeholder="Optional"]'
  const recipient = "#notification-recipient"
  const password = "input[type=password]"
  const save = () => click("Save settings")
  await live("notifications")
  assert.ok(await free())
  for (const selector of [smtp, footer, recipient]) {
    const before = await value(selector)
    await type(selector, "typed.example.test")
    assert.equal(await free(), false, selector)
    await type(selector, before)
    await wait('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
  }
  await evaluate('document.querySelector("[aria-label=\\"Remove orders@example.test\\"]").click()')
  assert.equal(await free(), false)
  await type(recipient, "orders@example.test")
  await click("Add recipient")
  await wait('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
  await click("Replace password")
  await wait(field(password))
  assert.ok(await free(), "an empty password field loses nothing")
  await type(password, secret)
  assert.equal(await free(), false)
  await sizes("notifications")
  await noSecret()
  await type(password, "")
  assert.ok(await free())
  await click("Cancel password change")
  await click("Remove password")
  assert.equal(await free(), false)
  await click("Cancel password change")
  await clean()

  await live("notifications")
  await type(footer, "Typed footer")
  await evaluate('window.fake.mail = { ...window.fake.mail, host: "mail.example.test", brandName: "Other" }')
  await wait(field(smtp) + '.value === "mail.example.test"')
  const reads = await evaluate("window.fake.reads")
  await wait("window.fake.reads > " + (reads + 1))
  assert.equal(await value(footer), "Typed footer", "a background read keeps typed input")
  assert.equal(await value('input[placeholder="STYRIMP"]'), "Other")
  await type(footer, "")
  await wait('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
  await type(recipient, "new@example.test")
  await evaluate('window.fake.mail = { ...window.fake.mail, host: "relay.example.test" }')
  await wait(field(smtp) + '.value === "relay.example.test"')
  await type(recipient, "")
  await clean()

  await live("notifications")
  await type(smtp, "relay.example.test")
  await click("Replace password")
  await type(password, secret)
  await evaluate('window.fake.answer = "refused"')
  await save()
  await wait('document.body.innerText.includes("The change was refused.")')
  assert.equal(await value(password), secret, "a failed save keeps the password")
  assert.equal(await value(smtp), "relay.example.test")
  await menu()
  await keep()
  await evaluate('window.fake.answer = "ended"')
  await save()
  await endSession()
  assert.equal(await value(password), secret, "an ended session keeps the password")
  assert.equal(await value(smtp), "relay.example.test")
  assert.equal(await free(), false)
  await noSecret()
  await evaluate('window.fake.answer = "held"')
  await save()
  await wait("window.fake.posts.length === 3")
  assert.equal(await free(), false, "the browser warns while the save runs")
  await evaluate('window.fake.answer = "ok"; window.fake.release()')
  await wait('document.body.innerText.includes("Notification settings saved.")')
  assert.ok(!await evaluate(field(password)))
  await noSecret()
  await clean()

  await live("notifications")
  await type('input[placeholder="notifications@example.test"]', "relay@example.test")
  await type(footer, "Typed footer")
  await evaluate('window.fake.answer = "branding-refused"')
  await save()
  await wait('document.body.innerText.includes("Mail server and staff settings saved.")')
  assert.equal(await value(footer), "Typed footer", "the part that failed stays")
  assert.equal(await free(), false)
  await menu()
  await discard()
  await left()

  // Accounting
  const address = "input[name=address]"
  const token = "#accounting-token"
  const allow = '.customers-toggle-row input'
  await live("accounting")
  assert.ok(await free())
  await type(address, "https://other.invalid")
  assert.equal(await free(), false)
  await type(address, "https://bridge.invalid")
  await evaluate(field(allow) + ".click()")
  assert.equal(await free(), false)
  await evaluate(field(allow) + ".click()")
  await wait('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
  await type(token, secret)
  assert.equal(await free(), false)
  await sizes("accounting")
  await noSecret()
  await type(token, "")
  await clean()

  await live("accounting")
  await type(token, secret)
  for (const answer of ["refused", "ended"]) {
    await evaluate(`window.fake.answer = "${answer}"`)
    await click("Save settings")
    if (answer === "ended") await endSession()
    else await wait('document.body.innerText.includes("The change was refused.")')
    await wait(button("Save settings") + " && !" + button("Save settings") + ".disabled")
    assert.equal(await value(token), secret, answer + " keeps the token")
    assert.equal(await free(), false)
  }
  await evaluate('window.fake.answer = "held"')
  await click("Save settings")
  await wait("window.fake.posts.length === 3")
  assert.equal(await free(), false, "the browser warns while the save runs")
  await evaluate('window.fake.answer = "ok"; window.fake.release()')
  await wait('document.body.innerText.includes("Accounting settings saved.")')
  assert.equal(await value(token), "")
  await noSecret()
  await clean()

  // Back within the console, for each form. The preview forms save in the page.
  const command = async label => {
    await evaluate('document.querySelector(".command-trigger").click()')
    await wait('document.querySelector(".command-dialog[open]")')
    await evaluate(`[...document.querySelectorAll(".command-result")].find(el => el.querySelector(".command-result-label")?.textContent === "${label}").click()`)
  }
  const open = async label => {
    await visit("admin-overview")
    await command(label)
    await wait(`location.pathname.endsWith("/${label.toLowerCase()}") && document.querySelector("h1")?.textContent === "${label}"`)
  }
  for (const [label, selector, saved] of [["General", host, "General settings saved."],
    ["Notifications", 'input[placeholder="notifications@example.test"]', "Notification settings saved."], ["Accounting", address, "Accounting settings saved."]]) {
    await open(label)
    await wait(field(selector))
    const typed = { General: "typed.example.test", Notifications: "typed@example.test", Accounting: "https://typed.invalid" }[label]
    await type(selector, typed)
    const here = await evaluate("location.href")
    await evaluate("history.back()")
    await keep()
    assert.equal(await evaluate("location.href"), here)
    assert.equal(await value(selector), typed)
    await evaluate("history.back()")
    await discard()
    await left()
    await open(label)
    const before = await value(selector)
    await type(selector, typed)
    // A discard that leads to the same page closes the question and shows the saved values.
    await command(label)
    await discard()
    await wait("!" + question + " && " + field(selector) + ".value === " + JSON.stringify(before))
    assert.ok(await free())
    await type(selector, typed)
    if (label === "Accounting") await type(token, secret)
    await click("Save settings")
    if (label === "General") await click("Apply settings")
    await wait(`document.body.innerText.includes("${saved}")`)
    assert.ok(await free(), label + " is clean after saving")
    await evaluate("history.back()")
    await left()
  }

  // The customer number in the Accounting details is typed input too.
  await open("Accounting")
  const row = '[...document.querySelectorAll("tbody tr")].find(r => r.innerText.includes("Not linked"))?.querySelector("[aria-haspopup=dialog]")'
  await wait(row)
  await evaluate(row + ".click()")
  const number = "dialog[open] input[name=number]"
  await type(number, "0084")
  assert.equal(await free(), false)
  await evaluate("history.back()")
  await keep()
  await wait(`document.activeElement === ${field(number)}`)
  assert.equal(await value(number), "0084")
  await click("Link number")
  await wait('document.body.innerText.includes("Customer number linked.")')
  assert.ok(await free())
  // A fresh page has an unlinked customer again.
  await open("Accounting")
  await wait(row)
  await evaluate(row + ".click()")
  await type(number, "0085")
  await evaluate("history.back()")
  await discard()
  await left()

  // Another administrator's changes, a sign-in that ends and fields that go away. Each case opens its own page.
  const other = changes => evaluate(`window.fake.mail = { ...window.fake.mail, ...${JSON.stringify(changes)} }`)
  const posts = () => evaluate("window.fake.posts")
  const nextRead = async () => {
    const reads = await evaluate("window.fake.reads")
    await wait("window.fake.reads > " + (reads + 1))
  }
  const saveButton = button("Save settings")
  // The change arrives between the last background read and the click.
  const changeAndSave = changes => evaluate(`window.fake.mail = { ...window.fake.mail, ...${JSON.stringify(changes)} }; ${saveButton}.click()`)
  const listed = () => evaluate('[...document.querySelectorAll("ul[aria-label=Recipients] li > span")].map(item => item.textContent)')
  const port = 'form input[type=number]'
  const theirs = { enabled: false, recipients: ["new@example.test"], from: "new@example.test", revision: "theirs" }
  const signOut = async () => {
    await evaluate('document.querySelector(".portal-signout-button").click()')
    await wait('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
  }
  const withPassword = async () => {
    await live("notifications")
    await click("Replace password")
    await type(password, secret)
  }
  // A second entry of the same page, so that Back stays in this document.
  const again = async page => {
    await evaluate(`window.next.router.push("/preview/${page}?state=live&again=1")`)
    await wait('location.search.includes("again=1")')
    await delay(300)
  }
  // Menu, command palette and Back go nowhere and ask nothing. The browser warns about closing the tab.
  const stays = async () => {
    const here = await evaluate("location.href")
    for (const leave of [() => evaluate("history.back()"), menu, () => command("Overview")]) {
      await leave()
      await delay(300)
      assert.equal(await evaluate("location.href"), here)
      assert.ok(!await evaluate(question))
    }
    assert.equal(await free(), false)
  }
  // A real click. Chrome treats Back differently after one.
  const press = async target => {
    await wait(target + " && !" + target + ".disabled")
    await evaluate(target + '.scrollIntoView({ block: "center", behavior: "instant" })')
    await delay(100)
    const at = await evaluate(`(() => { const box = ${target}.getBoundingClientRect(); return { x: box.left + box.width / 2, y: box.top + box.height / 2 } })()`)
    for (const type of ["mousePressed", "mouseReleased"]) await send("Input.dispatchMouseEvent", { type, ...at, button: "left", clickCount: 1 })
  }
  // The first fieldset on the page belongs to the theme switch.
  const brandingBlocked = 'document.querySelector("#branding-title").closest("section").querySelector("fieldset").disabled'
  const cases = [
    ["1 fresh values of untouched fields are saved with a new password", async () => {
      await withPassword()
      await changeAndSave(theirs)
      await wait("window.fake.posts.length === 1")
      const [sent] = await posts()
      assert.deepEqual([sent.host, sent.enabled, sent.recipients, sent.from, sent.password, sent.revision],
        ["smtp.example.test", false, ["new@example.test"], "new@example.test", secret, "theirs"])
    }],
    ["1 a password is not sent to a server changed just before the save", async () => {
      await withPassword()
      await changeAndSave({ ...theirs, host: "new.example.test" })
      await wait('document.body.innerText.includes("Your password has not been sent.")')
      assert.ok(await evaluate('document.body.innerText.includes("Not saved. Check the notice about the mail server above.")'))
      await delay(300)
      assert.equal((await posts()).length, 0)
      assert.equal(await value(smtp), "new.example.test")
      assert.equal(await value(password), secret)
      assert.equal(await free(), false)
      await noSecret()
      await click("Use the server shown")
      await click("Save settings")
      await wait("window.fake.posts.length === 1")
      const [sent] = await posts()
      assert.deepEqual([sent.host, sent.enabled, sent.password], ["new.example.test", false, secret])
    }],
    ["1 a server changed during a background read is shown and holds the password", async () => {
      await withPassword()
      await type(smtp, "relay.example.test")
      await other({ port: 2525 })
      await wait(field(port) + '.value === "2525"')
      assert.equal(await value(smtp), "relay.example.test")
      await wait('document.body.innerText.includes("Someone else changed the mail server.")')
      await wait(saveButton + ".disabled")
      await fits("server-changed", 'document.querySelector("#notification-server [role=alert]")')
      await evaluate('document.querySelector("#notification-server").requestSubmit()')
      await delay(300)
      assert.equal((await posts()).length, 0)
      await click("Cancel password change")
      await wait('!document.body.innerText.includes("Someone else changed the mail server.")')
    }],
    ["1 removing a password keeps the other fields fresh", async () => {
      await live("notifications")
      await click("Remove password")
      await changeAndSave(theirs)
      await wait("window.fake.posts.length === 1")
      const [sent] = await posts()
      assert.deepEqual([sent.enabled, sent.recipients, sent.removePassword], [false, ["new@example.test"], true])
    }],
    ["2 a retry after a changed host keeps what the other person set", async () => {
      await live("general")
      await type(host, "proxy.example.test")
      await saveGeneral()
      await wait("window.fake.posts.length === 1")
      await evaluate("window.fake.general.values = { ...window.fake.general.values, backgroundJobs: false }")
      await finish("changed")
      await wait('document.body.innerText.includes("Settings changed before")')
      assert.equal(await value(host), "proxy.example.test")
      assert.equal(await evaluate(field(toggle) + ".checked"), false)
      await saveGeneral()
      await wait("window.fake.posts.length === 2")
      const [, retry] = await posts()
      assert.deepEqual([retry.revision, retry.values.externalHostname, retry.values.backgroundJobs], ["next", "proxy.example.test", false])
    }],
    ["3 a sign-in that ends after the change was accepted keeps the input", async () => {
      await live("general")
      await type(host, "proxy.example.test")
      await saveGeneral()
      await wait("window.fake.posts.length === 1")
      await evaluate("window.fake.signedOut = true")
      await wait('document.body.innerText.includes("Your sign-in has ended.") || !location.pathname.endsWith("/general")')
      assert.ok(await evaluate('location.pathname.endsWith("/general")'), "the page stays")
      assert.ok(await evaluate('document.body.innerText.includes("may already be applied")'))
      assert.equal(await value(host), "proxy.example.test")
      assert.equal(await free(), false)
      await fits("sign-in-ended", '[...document.querySelectorAll(".notice-banner")].find(item => item.innerText.includes("Your sign-in has ended."))')
      const reads = await evaluate("window.fake.reads")
      await delay(600)
      assert.equal(await evaluate("window.fake.reads"), reads, "no more status reads")
      await menu()
      await keep()
    }],
    ["4 a recipient removed and added again follows the saved list", async () => {
      await live("notifications")
      await evaluate('document.querySelector("[aria-label=\\"Remove orders@example.test\\"]").click()')
      await type(recipient, "orders@example.test")
      await click("Add recipient")
      await other({ recipients: ["new@example.test"] })
      await nextRead()
      await delay(100)
      assert.deepEqual(await listed(), ["new@example.test"])
      assert.ok(await free())
      assert.ok(await evaluate(saveButton + ".disabled"))
    }],
    ...["cancel", "save", "sign-out", "page hide"].map(action => ["5 a password field leaves empty after " + action, async () => {
      await withPassword()
      await evaluate(`window.lastField = ${field(password)}; window.fake.answer = "refused"`)
      await click("Save settings")
      await wait('document.body.innerText.includes("The change was refused.")')
      assert.equal(await value(password), secret)
      if (action === "cancel") await click("Cancel password change")
      if (action === "save") { await evaluate('window.fake.answer = "ok"'); await click("Save settings") }
      if (action === "sign-out") await signOut()
      if (action === "page hide") await evaluate('window.dispatchEvent(new PageTransitionEvent("pagehide", { persisted: true }))')
      await wait("!" + field(password))
      assert.equal(await evaluate("window.lastField.value"), "")
    }]),
    ["a filled recipient field stays usable when the list fills up", async () => {
      await live("notifications")
      await type(recipient, "late@example.test")
      await other({ recipients: Array.from({ length: 20 }, (_, i) => "r" + i + "@example.test") })
      await wait('document.body.innerText.includes("20 of 20 recipients")')
      assert.equal(await evaluate(field(recipient) + ".disabled"), false)
      await type(recipient, "")
      await wait(field(recipient) + ".disabled")
    }],
    ["focus stays in the Apply dialog after Back and Escape", async () => {
      await visit("admin-overview")
      await command("General")
      await type(host, "typed.example.test")
      await click("Save settings")
      await wait('document.querySelector(".modal-card")')
      await evaluate("history.back()")
      await ask()
      await escape()
      await wait("!" + question)
      await delay(100)
      assert.ok(await evaluate('Boolean(document.activeElement.closest(".modal-card"))'))
    }],
    ["spaces around footer text are no change", async () => {
      await live("notifications")
      await type(footer, "   ")
      assert.ok(await free())
      assert.ok(await evaluate(saveButton + ".disabled"))
      await nextRead()
      assert.equal(await value(footer), "   ", "a background read leaves the field alone")
    }],
    ...["Close", "header", "Escape"].map(way => ["closing the customer number with " + way + " asks first", async () => {
      await open("Accounting")
      await wait(row)
      await evaluate(row + ".click()")
      await type(number, "0084")
      const close = () => way === "Escape" ? escape() : way === "header"
        ? evaluate('document.querySelector("dialog[open] [aria-label=Close]").click()')
        : click("Close", 'document.querySelector("dialog[open] footer")')
      await close()
      await delay(200)
      assert.ok(await evaluate("Boolean(" + question + " && " + field(number) + ")"), "the number is still there")
      await keep()
      assert.equal(await value(number), "0084")
      await close()
      await discard()
      await wait("!" + field(number) + " && !" + question)
      // Nothing typed closes at once.
      await evaluate(row + ".click()")
      await wait(field(number))
      await close()
      await wait("!" + field(number))
      assert.ok(!await evaluate(question))
    }]),
    ...["sign-out", "page hide", "an ended sign-in"].map(way => ["no password is sent after " + way + " while the settings are read", async () => {
      await withPassword()
      await type(smtp, "draft.example.test")
      await evaluate(`window.fake.holdRead = true; ${saveButton}.click()`)
      await wait("window.fake.heldReads.length")
      if (way === "sign-out") await evaluate('document.querySelector(".portal-signout-button").click()')
      if (way === "page hide") await evaluate('window.dispatchEvent(new PageTransitionEvent("pagehide", { persisted: true }))')
      if (way === "an ended sign-in") {
        await evaluate('window.dispatchEvent(new Event("styrimp:sign-in-ended"))')
        await endSession()
      }
      await evaluate("window.fake.holdRead = false; window.fake.heldReads.forEach(done => done())")
      await delay(300)
      assert.equal((await posts()).length, 0)
      if (way === "sign-out" || way === "page hide") assert.equal(await value(smtp), "smtp.example.test", "the discarded host stays away")
      if (way === "an ended sign-in") {
        assert.deepEqual([await value(smtp), await value(password)], ["draft.example.test", secret])
        await wait(saveButton + " && !" + saveButton + ".disabled")
        assert.equal(await free(), false)
      }
    }]),
    ["a mail save that was left sends no branding and changes nothing", async () => {
      await live("notifications")
      const from = 'input[placeholder="notifications@example.test"]'
      await type(from, "relay@example.test")
      await type(footer, "Typed footer")
      await evaluate('window.fake.answer = "held"')
      await click("Save settings")
      await wait("window.fake.posts.length === 1")
      await evaluate('document.querySelector(".portal-signout-button").click()')
      await evaluate('window.fake.answer = "ok"; window.fake.release()')
      await delay(300)
      assert.equal((await posts()).length, 1)
      // A later read may show what the first request saved. The branding was never sent.
      assert.equal(await value(footer), "")
      assert.ok(!await evaluate('document.body.innerText.includes("Notification settings saved.")'))
    }],
    ["a logo read after the form was cleared is not applied", async () => {
      await live("notifications")
      await evaluate(`(() => {
        const decode = HTMLImageElement.prototype.decode
        HTMLImageElement.prototype.decode = async function () {
          await new Promise(done => { window.releaseLogo = done })
          await decode.call(this)
          window.decoded = true
        }
        const canvas = document.createElement("canvas")
        canvas.width = canvas.height = 2
        const bytes = Uint8Array.from(atob(canvas.toDataURL("image/png").split(",")[1]), c => c.charCodeAt(0))
        const files = new DataTransfer()
        files.items.add(new File([bytes], "logo.png", { type: "image/png" }))
        const input = document.querySelector('input[aria-label="Logo file"]')
        input.files = files.files
        input.dispatchEvent(new Event("change", { bubbles: true }))
      })()`)
      await wait("window.releaseLogo")
      await evaluate('window.dispatchEvent(new PageTransitionEvent("pagehide", { persisted: true }))')
      await evaluate("window.releaseLogo()")
      await wait("window.decoded")
      await delay(200)
      assert.ok(await free())
      assert.ok(!await evaluate('document.body.innerText.includes("Remove logo")'))
      await wait("!" + brandingBlocked)
    }],
    ["a token save that was left changes nothing", async () => {
      await live("accounting")
      await type(address, "https://typed.invalid")
      await type(token, secret)
      await evaluate('window.fake.answer = "held"')
      await click("Save settings")
      await wait("window.fake.posts.length === 1")
      await evaluate('window.dispatchEvent(new PageTransitionEvent("pagehide", { persisted: true }))')
      await evaluate('window.fake.answer = "ok"; window.fake.release()')
      await delay(300)
      assert.ok(!await evaluate('document.body.innerText.includes("Accounting settings saved.")'))
      assert.equal(await value(address), "https://bridge.invalid")
      assert.ok(await free())
    }],
    ["a customer number save that was left changes nothing", async () => {
      await live("accounting")
      await wait(row)
      await evaluate(row + ".click()")
      await type(number, "0086")
      await evaluate('window.fake.answer = "held"')
      await click("Link number")
      await wait("window.fake.posts.length === 1")
      await evaluate('window.dispatchEvent(new PageTransitionEvent("pagehide", { persisted: true }))')
      await evaluate('window.fake.answer = "ok"; window.fake.release()')
      await delay(300)
      assert.ok(!await evaluate('document.body.innerText.includes("Customer number linked.")'))
      assert.ok(!await evaluate('[...document.querySelectorAll("tbody tr")].some(item => item.innerText.includes("0086"))'))
      await click("Close", 'document.querySelector("dialog[open] footer")')
    }],
    ["a general save that was left changes nothing", async () => {
      await live("general")
      await type(host, "proxy.example.test")
      await evaluate('window.fake.answer = "held"')
      await saveGeneral()
      await wait("window.fake.posts.length === 1")
      await evaluate('document.querySelector(".portal-signout-button").click()')
      await evaluate('window.fake.answer = "refused"; window.fake.release()')
      await delay(300)
      assert.ok(!await evaluate('document.body.innerText.includes("The change was refused.")'))
      assert.equal(await value(host), "access.example.test")
    }],
    ["a host written differently is no edit and follows the next read", async () => {
      await live("general")
      await type(host, " ACCESS.Example.Test ")
      assert.ok(await free())
      await nextRead()
      assert.equal(await value(host), " ACCESS.Example.Test ", "an unchanged saved value leaves the field alone")
      await evaluate('window.fake.general = { ...window.fake.general, values: { ...window.fake.general.values, externalHostname: "newer.example.test" } }')
      await wait(field(host) + '.value === "newer.example.test"')
      assert.ok(await free())
    }],
    ["a retry keeps a newer host over one written differently", async () => {
      await live("general")
      await type(host, " ACCESS.Example.Test ")
      await evaluate(field(toggle) + ".click()")
      await saveGeneral()
      await wait("window.fake.posts.length === 1")
      await evaluate('window.fake.general.values = { ...window.fake.general.values, externalHostname: "newer.example.test" }')
      await finish("changed")
      await wait('document.body.innerText.includes("Settings changed before")')
      assert.equal(await value(host), "newer.example.test")
      await saveGeneral()
      await wait("window.fake.posts.length === 2")
      const [, retry] = await posts()
      assert.deepEqual([retry.values.externalHostname, retry.values.backgroundJobs], ["newer.example.test", false])
    }],
    ["Back adds no second question over the customer number", async () => {
      await open("Accounting")
      await wait(row)
      await evaluate(row + ".click()")
      await type(number, "0087")
      await click("Close", 'document.querySelector("dialog[open] footer")')
      await ask()
      const here = await evaluate("location.href")
      await evaluate("history.back()")
      await delay(300)
      assert.equal(await evaluate('document.querySelectorAll("dialog[role=alertdialog][open]").length'), 1)
      assert.equal(await evaluate("location.href"), here)
      await keep()
      assert.equal(await value(number), "0087")
      await click("Close", 'document.querySelector("dialog[open] footer")')
      await discard()
      await wait("!" + field(number))
    }],
    ["a rollback after a pending read keeps the edit", async () => {
      await live("general")
      await type(host, "proxy.example.test")
      await evaluate(field(toggle) + ".click()")
      await evaluate("window.confirmed = window.fake.general.values")
      await saveGeneral()
      await wait("window.fake.posts.length === 1")
      // While the host works, the reported values are the requested ones. They are not saved yet.
      await evaluate("window.fake.general = { ...window.fake.general, values: window.fake.requested }")
      await nextRead()
      await delay(100)
      assert.ok(await evaluate('document.body.innerText.includes("Applying settings")'))
      assert.deepEqual([await value(host), await evaluate(field(toggle) + ".checked"), await evaluate(saveButton + ".disabled")], ["proxy.example.test", false, true])
      await evaluate(`window.fake.general = { ...window.fake.general, pending: false, revision: "next", values: window.confirmed,
        lastResult: { requestId: "request-1", state: "restored" } }`)
      await wait('document.body.innerText.includes("The host restored the previous settings")')
      assert.deepEqual([await value(host), await evaluate(field(toggle) + ".checked"), await evaluate(saveButton + ".disabled")], ["proxy.example.test", false, false])
      assert.equal(await free(), false)
      await saveGeneral()
      await wait("window.fake.posts.length === 2")
      const [, retry] = await posts()
      assert.deepEqual([retry.values.externalHostname, retry.values.backgroundJobs], ["proxy.example.test", false])
    }],
    ["a page opened while a change is pending shows it and then the confirmed values", async () => {
      await visit("general?state=live&pending=1")
      await resize(1440)
      await wait('document.body.innerText.includes("Applying settings")')
      assert.ok(await evaluate(field(host) + ".disabled && " + saveButton + ".disabled"))
      await evaluate('window.fake.general = { ...window.fake.general, values: { ...window.fake.general.values, externalHostname: "newer.example.test", backgroundJobs: false } }')
      await wait(field(host) + '.value === "newer.example.test"')
      await evaluate('window.fake.general = { ...window.fake.general, pending: false, revision: "next" }')
      await wait("!" + field(host) + ".disabled")
      assert.deepEqual([await value(host), await evaluate(field(toggle) + ".checked")], ["newer.example.test", false])
      assert.ok(await free())
      await type(host, "typed.example.test")
      assert.equal(await free(), false)
    }],
    ...["the settings are read", "the mail settings are sent"].map(moment => ["a save holds the page while " + moment, async () => {
      const from = 'input[placeholder="notifications@example.test"]'
      await live("notifications")
      await again("notifications")
      await type(from, "relay@example.test")
      await type(footer, "Typed footer")
      const reading = moment === "the settings are read"
      await evaluate(reading ? `window.fake.holdRead = true; ${saveButton}.click()` : `window.fake.answer = "held"; ${saveButton}.click()`)
      await wait(reading ? "window.fake.heldReads.length" : "window.fake.posts.length === 1")
      await stays()
      await evaluate(reading ? "window.fake.holdRead = false; window.fake.heldReads.forEach(done => done())" : 'window.fake.answer = "ok"; window.fake.release()')
      await wait('document.body.innerText.includes("Notification settings saved.")')
      const sent = await posts()
      assert.deepEqual([sent.length, sent[0].from, sent[1].brandFooter], [2, "relay@example.test", "Typed footer"])
      await clean()
    }]),
    // Chrome lets a second Back through whatever the page answers. The save was asked for and still arrives in full.
    ...["the settings are read", "the mail server is saved"].flatMap(moment => [false, true].map(out =>
      [`leaving with Back twice while ${moment}${out ? " and signing out sends nothing more" : " saves everything"}`, async () => {
        await live("general")
        await evaluate('window.next.router.push("/preview/notifications?state=live")')
        await wait('location.pathname.endsWith("/notifications") && ' + field(footer))
        await delay(500)
        await click("Replace password")
        await type(password, secret)
        await type(footer, "Typed footer")
        const reading = moment === "the settings are read"
        await evaluate(reading ? "window.fake.holdRead = true" : 'window.fake.answer = "held"')
        await press(saveButton)
        await wait(reading ? "window.fake.heldReads.length" : "window.fake.posts.length === 1")
        for (let i = 0; i < 4 && await evaluate('location.pathname.endsWith("/notifications")'); i++) {
          const { entries, currentIndex } = await send("Page.getNavigationHistory")
          await send("Page.navigateToHistoryEntry", { entryId: entries[currentIndex - 1].id })
          await delay(500)
        }
        await wait('location.pathname.endsWith("/general") && !' + field(footer))
        if (out) await evaluate('window.dispatchEvent(new Event("styrimp:signing-out"))')
        await evaluate('window.fake.holdRead = false; window.fake.answer = "ok"; window.fake.heldReads.forEach(done => done()); window.fake.release()')
        await delay(500)
        const sent = await posts()
        assert.equal(sent.length, out ? reading ? 0 : 1 : 2)
        if (!out) assert.deepEqual([sent[0].password, sent[1].brandFooter], [secret, "Typed footer"])
        await noSecret()
      }])),
    ["sign-out ends the hold at once and nothing is sent", async () => {
      await withPassword()
      await again("notifications")
      await evaluate(`window.fake.holdRead = true; ${saveButton}.click()`)
      await wait("window.fake.heldReads.length")
      await stays()
      await evaluate('document.querySelector(".portal-signout-button").click()')
      assert.ok(await free())
      await evaluate("window.fake.holdRead = false; window.fake.heldReads.forEach(done => done())")
      await delay(300)
      assert.equal((await posts()).length, 0)
      await clean()
    }],
    ...["Save settings", "Confirm removal"].map(action => ["accounting holds the page during " + action, async () => {
      await live("accounting")
      await again("accounting")
      if (action === "Save settings") await type(token, secret)
      else await click("Remove token")
      await evaluate('window.fake.answer = "held"')
      await click(action)
      await wait("window.fake.posts.length === 1")
      await stays()
      await evaluate('window.fake.answer = "ok"; window.fake.release()')
      await wait('/Accounting settings saved|Token removed/.test(document.body.innerText)')
      await clean()
    }]),
    ["a write that never answers lets go of the page", async () => {
      await live("accounting")
      await type(token, secret)
      await evaluate('window.fake.answer = "held"; window.fake.quick = true')
      await click("Save settings")
      await wait('document.body.innerText.includes("Could not confirm the change.")')
      assert.equal(await value(token), secret)
      await menu()
      await keep()
    }],
    ["linking a customer number holds the page", async () => {
      await live("accounting")
      await again("accounting")
      await wait(row)
      await evaluate(row + ".click()")
      await type(number, "0088")
      await evaluate('window.fake.answer = "held"')
      await click("Link number")
      await wait("window.fake.posts.length === 1")
      const here = await evaluate("location.href")
      await evaluate("history.back()")
      await delay(300)
      assert.equal(await evaluate("location.href"), here)
      assert.equal(await free(), false)
      await evaluate('window.fake.answer = "ok"; window.fake.release()')
      await wait('document.body.innerText.includes("Customer number linked.")')
      assert.ok(await free())
      await click("Close", 'document.querySelector("dialog[open] footer")')
    }],
    ["a general request holds the page and a refusal keeps the input", async () => {
      await live("general")
      await again("general")
      await type(host, "proxy.example.test")
      await evaluate('window.fake.answer = "held"')
      await saveGeneral()
      await wait("window.fake.posts.length === 1")
      await stays()
      await evaluate('window.fake.answer = "refused"; window.fake.release()')
      await wait('document.body.innerText.includes("The change was refused.")')
      assert.equal(await value(host), "proxy.example.test")
      await menu()
      await keep()
    }],
    ["a general request without an answer asks before the input is left", async () => {
      await live("general")
      await type(host, "proxy.example.test")
      await evaluate('window.fake.answer = "lost"')
      await saveGeneral()
      await wait("window.fake.posts.length === 1")
      await delay(400)
      await menu()
      await delay(300)
      assert.ok(await evaluate("Boolean(" + question + ")"), "the page asks")
      await keep()
      assert.equal(await value(host), "proxy.example.test")
    }],
    ["reading a logo holds nothing", async () => {
      await live("notifications")
      await evaluate(`(() => {
        HTMLImageElement.prototype.decode = () => new Promise(() => {})
        const files = new DataTransfer()
        files.items.add(new File(["x"], "logo.png", { type: "image/png" }))
        const input = document.querySelector('input[aria-label="Logo file"]')
        input.files = files.files
        input.dispatchEvent(new Event("change", { bubbles: true }))
      })()`)
      await wait(brandingBlocked)
      await clean()
    }],
  ]
  for (const [name, run] of cases) {
    try {
      await run()
      // Leaves the page clean, so that the next case can open its own.
      await signOut()
    } catch (error) { throw new Error(name, { cause: error }) }
  }

  await send("Page.removeScriptToEvaluateOnNewDocument", { identifier })
  console.log("Settings leave guard checks passed in Chrome")
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  await withPreview(async newTab => {
    let prompts = 0
    const tab = await newTab(event => {
      if (event === "Page.javascriptDialogOpening") {
        prompts++
        void tab.send("Page.handleJavaScriptDialog", { accept: false })
      }
    })
    await checkSettingsGuard(tab)
    assert.equal(prompts, 0, "discard never asks twice")
    // The browser's own warning on reload, for each form.
    for (const [page, selector] of [["general", "input[aria-describedby=host-hint]"],
      ["notifications", "#notification-recipient"], ["accounting", "input[name=address]"]]) {
      await tab.visit(page)
      await tab.evaluate(`document.querySelector("${selector}").focus()`)
      await tab.send("Input.dispatchKeyEvent", { type: "keyDown", key: "a", code: "KeyA", text: "a", windowsVirtualKeyCode: 65 })
      await tab.wait('!window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
      const typed = await tab.evaluate(`document.querySelector("${selector}").value`)
      const expected = prompts + 1
      await tab.send("Page.reload")
      for (let i = 0; i < 50 && prompts < expected; i++) await delay(20)
      assert.equal(prompts, expected, page)
      assert.equal(await tab.evaluate(`document.querySelector("${selector}").value`), typed)
      // Type the saved value back so that the next visit leaves without a warning.
      await tab.evaluate(`document.querySelector(".portal-signout-button").click()`)
      await tab.wait('window.dispatchEvent(new Event("beforeunload", { cancelable: true }))')
    }
  })
}
