import { checkQuotations } from "./check-quotations.mjs"
import { checkAccounting } from "./check-accounting.mjs"
import { checkSettingsGuard } from "./check-settings-guard.mjs"
import { checkManifestPrivacy, checkRegistrationDialogs } from "./check-manifest.mjs"
import { checkAutopilotLists } from "./check-autopilot-lists.mjs"
import { checkRegistration } from "./check-registration.mjs"
import { checkSubscriptions } from "./check-subscriptions.mjs"
import { checkCustomers } from "./check-customers.mjs"
import { checkCustomerTags } from "./check-customer-tags.mjs"
import { checkConnections } from "./check-connections.mjs"
import { checkDiscovery } from "./check-discovery.mjs"
import { checkPortalSettings } from "./check-portal-settings.mjs"
import { checkCustomerApp } from "./check-customer-app.mjs"
import { checkAppReplacement } from "./check-app-replacement.mjs"
import { checkFirstRun } from "./check-first-run.mjs"
import assert from "node:assert/strict"
import { createHash } from "node:crypto"
import { readFileSync } from "node:fs"
import { checkCustomerRequests } from "./check-customer-requests.mjs"
import { checkChangeRequests } from "./check-change-requests.mjs"
import { checkApprovedVisible, checkRenewals, checkRenewalPlanner, checkReopen } from "./check-renewals.mjs"
import { checkReturnWindows } from "./check-return-windows.mjs"
import { checkInventory } from "./check-inventory.mjs"
import { checkListActions } from "./check-list-actions.mjs"
import { checkLongLists } from "./check-long-lists.mjs"
import { checkBackdrop } from "./check-backdrop.mjs"
import { checkSeatComparison } from "./check-seat-comparison.mjs"
import { checkPartnerInvoices } from "./check-partner-invoices.mjs"
import { checkFavourites } from "./check-favourites.mjs"
import { checkConnectionStatus } from "./check-connection-status.mjs"
import { checkSecurityChecks } from "./check-security-checks.mjs"
import { checkRecurringSales } from "./check-recurring-sales.mjs"
import { withPreview } from "./console-browser.mjs"

const file = readFileSync(new URL("../../tools/console-reference.json", import.meta.url))
assert.equal(createHash("sha256").update(file).digest("hex"), "fe5eb529b07b62d7394b08bfd65d634f409c98dbb5fe698620fd50ecbbc901c0")
const { navigation: nav, icons, identity: { STYRIMP }, type, appearance, controlRadiusPx, ...reference } = JSON.parse(file)
const rgb = hex => "rgb(" + hex.slice(1).match(/../g).map(value => parseInt(value, 16)).join(", ") + ")"

// Executed in the page, using rendered elements even when a token has a local override.
function measure() {
  const find = selector => document.querySelector(selector)
  const style = selector => getComputedStyle(find(selector))
  const visible = selector => Boolean(find(selector).offsetWidth)
  const rows = [...document.querySelectorAll(".portal-nav-link")].filter(row => row.offsetWidth)
  const body = style("body")
  const marker = getComputedStyle(find(".portal-nav-link-active"), "::before")
  const gap = selector => [...document.querySelectorAll(selector)].filter(el => el.offsetWidth).map(el => parseFloat(getComputedStyle(el).rowGap))
  return {
    marker: marker.content !== "none" && marker.display !== "none" && marker.visibility === "visible" && Number(marker.opacity) === 1
      && parseFloat(marker.width) >= 2 && parseFloat(marker.height) >= 16,
    gaps: gap(".portal-nav, .portal-nav-group"),
    iconGaps: rows.map(row => {
      const icon = row.querySelector("svg").getBoundingClientRect()
      const label = row.querySelector("span").getBoundingClientRect()
      return Math.round(Math.max(label.left - icon.right, label.top - icon.bottom))
    }),
    sidebar: find(".portal-sidebar").offsetWidth, viewport: document.documentElement.clientWidth,
    toggle: visible(".portal-menu-toggle"), menu: visible(".portal-menu"), collapse: visible(".portal-collapse"),
    overflow: document.documentElement.scrollWidth - document.documentElement.clientWidth,
    heights: rows.map(row => row.offsetHeight),
    clipped: rows.filter(row => row.scrollWidth > row.clientWidth || !row.innerText.trim()).map(row => row.outerHTML),
    active: [...document.querySelectorAll(".portal-nav [aria-current=page]")].map(link => link.textContent),
    colours: [body.backgroundColor, style(".command-trigger").backgroundColor, body.color, style(".command-trigger").color,
      marker.backgroundColor,
      style(".overview .ui-button-default").backgroundColor, style(".overview .ui-button-default").color],
    radius: [".command-trigger", ".topbar-button", ".overview .ui-button-default", ".portal-signout-button"].map(selector => parseFloat(style(selector).borderRadius)),
    stack: body.fontFamily.replaceAll('"', "").split(", "),
    lineHeight: parseFloat(body.lineHeight) / parseFloat(body.fontSize),
    text: Object.fromEntries(Object.entries({ page: "h1", section: ".overview-panel-title h2", body: "body",
      supporting: ".command-trigger", metadata: ".portal-version" }).map(([role, selector]) =>
      [role, [parseFloat(style(selector).fontSize), Number(style(selector).fontWeight)]])),
  }
}

async function checkLayout(tab, width, theme, touch = false, collapsed = false) {
  const m = await tab.evaluate('(' + measure + ')()')
  const label = width + "px " + theme
  const drawer = width <= nav.drawerMaxPx
  const rail = width <= nav.railMaxPx || collapsed
  const expected = drawer ? m.viewport : rail ? nav.railPx : width <= nav.compactMaxPx ? nav.compactPx : nav.desktopPx
  assert.equal(m.sidebar, expected, label + " sidebar width")
  assert.equal(m.toggle, drawer, label + " menu toggle")
  assert.equal(m.menu, !drawer, label + " menu visibility")
  assert.equal(m.collapse, width >= nav.desktopChoiceMinPx, label + " collapse control")
  assert.equal(m.overflow, 0, label + " horizontal overflow")
  assert.deepEqual(m.active, ["Overview"])
  assert.deepEqual(m.clipped, [], label + " clipped or unlabelled navigation")
  assert.ok(m.heights.every(height => height >= (touch ? nav.touchMinPx : nav.rowMinPx)), label + " navigation height")
  const { canvas, surface, text, secondaryText } = reference[theme]
  assert.deepEqual(m.colours, [canvas, surface, text, secondaryText, STYRIMP.accent, STYRIMP.accent, STYRIMP.onAccent].map(rgb), label + " palette")
  if (!drawer) {
    assert.ok(m.marker, label + " active marker")
    assert.ok(m.gaps.every(gap => gap === reference.spacingPx[0]), label + " navigation spacing " + m.gaps)
    assert.ok(m.iconGaps.every(gap => gap === reference.spacingPx[rail ? 0 : 1]), label + " icon spacing " + m.iconGaps)
  }
  assert.ok(m.radius.every(radius => radius === controlRadiusPx), label + " control radius " + m.radius)
  assert.deepEqual(m.stack, type.stack)
  assert.equal(m.lineHeight, type.bodyLineHeight)
  for (const [role, [size, weight]] of Object.entries(m.text)) {
    assert.equal(size, type.referencePx[role], role + " size")
    assert.equal(weight, type.weights[["page", "section"].includes(role) ? 2 : 0], role + " weight")
  }
}

async function checkIcon(tab, role, parent = "") {
  const selector = parent + " svg.lucide-" + icons.map[role]
  const actual = await tab.evaluate(`(() => {
    const svg = document.querySelector('${selector}')
    if (!svg) return null
    const style = getComputedStyle(svg)
    return [parseFloat(style.width), parseFloat(style.height), parseFloat(style.strokeWidth), svg.getAttribute("viewBox")]
  })()`)
  assert.deepEqual(actual, [icons.sizePx, icons.sizePx, icons.stroke, "0 0 " + icons.viewBox + " " + icons.viewBox], role + " icon")
}

const escape = tab => tab.send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 })

async function checkFocus(tab) {
  // After a key press, focus set by script counts as keyboard focus.
  await tab.send("Input.dispatchKeyEvent", { type: "keyDown", key: "Shift", code: "ShiftLeft", windowsVirtualKeyCode: 16 })
  for (const selector of [".portal-nav a", ".portal-collapse", ".command-trigger", ".topbar-button", ".overview .ui-button-default"]) {
    const outline = await tab.evaluate(`(() => {
      const element = document.querySelector('${selector}')
      element.focus()
      const { outlineStyle, outlineWidth, outlineColor } = getComputedStyle(element)
      return outlineStyle === "solid" && parseFloat(outlineWidth) >= 2 && !outlineColor.endsWith(", 0)")
    })()`)
    assert.ok(outline, selector + " keyboard focus")
  }
}

async function drawer(tab) {
  const { evaluate, wait, resize } = tab
  const open = async () => {
    await evaluate('document.querySelector(".portal-menu-toggle").click()')
    await wait('document.querySelector(".portal-menu").offsetWidth')
    assert.ok(await evaluate(`[...document.querySelectorAll(".portal-nav a")].every(a => a.offsetHeight >= ${nav.touchMinPx})`))
  }
  const closed = async () => {
    await wait('!document.querySelector(".portal-menu").offsetWidth')
    // The close event returns focus. It arrives after the drawer has closed.
    await wait('document.activeElement.className === "portal-menu-toggle"')
  }
  await checkIcon(tab, "menu")
  await open()
  await checkIcon(tab, "close", ".portal-drawer .portal-menu-toggle")
  await evaluate('document.querySelector(".command-trigger").focus()')
  assert.ok(await evaluate('document.querySelector(".portal-drawer:modal").contains(document.activeElement)'), "background is inert")
  assert.equal(await evaluate('getComputedStyle(document.documentElement).overflowY'), "hidden")
  await escape(tab)
  await closed()
  // With the drawer dismissed, the other overlays return focus independently.
  for (const [trigger, overlay] of [["[popovertarget=account-menu]", "#account-menu:popover-open"], [".command-trigger", ".command-dialog[open]"]]) {
    await evaluate(`{ const button = document.querySelector("${trigger}"); button.focus(); button.click() }`)
    await wait(`document.querySelector("${overlay}")`)
    if (trigger.includes("account")) await wait(`document.querySelector("${trigger}").ariaExpanded === "true"`)
    await escape(tab)
    await wait(`!document.querySelector("${overlay}") && document.activeElement === document.querySelector("${trigger}")`)
    if (trigger.includes("account")) await wait(`document.querySelector("${trigger}").ariaExpanded === "false"`)
  }
  await open()
  // Keep the document alive long enough to inspect focus before navigation.
  await evaluate(`{
    const link = document.querySelector(".portal-nav a")
    link.addEventListener("click", event => event.preventDefault(), { once: true })
    link.focus()
    link.click()
  }`)
  await closed()
  await open()
  await resize(701)
  await wait('document.querySelector(".portal-menu-toggle").getAttribute("aria-expanded") === "false"')
  await wait('document.activeElement.getAttribute("aria-current") === "page"')
}

await withPreview(async newTab => {
  await checkManifestPrivacy(newTab)
  const tab = await newTab()
  const { evaluate, send, wait, visit, resize, scheme } = tab
  const click = selector => evaluate(`document.querySelector('${selector}').click()`)
  const choose = value => click('.appearance-option input[value="' + value + '"]')
  const overview = "admin-overview"
  // Record the initial state before the first frame containing product content.
  await send("Page.enable")
  await send("Page.addScriptToEvaluateOnNewDocument", { source: `
    const observer = new MutationObserver(() => {
      if (!document.querySelector(".portal-sidebar")) return
      observer.disconnect()
      window.initial = [document.documentElement.dataset.theme, document.querySelector(".portal-sidebar").offsetWidth]
    })
    observer.observe(document, { childList: true, subtree: true })
  ` })
  await scheme("light")
  await visit(overview)
  assert.deepEqual(await evaluate('[...document.querySelectorAll(".appearance-option input")].map(el => el.value)'), appearance.order)
  assert.equal(await evaluate('document.querySelector(".appearance-option input:checked").value'), appearance.default)
  for (const height of [768, 900]) {
    const touch = height === 900
    await send("Emulation.setTouchEmulationEnabled", { enabled: touch })
    for (const theme of ["light", "dark"]) {
      await scheme(theme)
      for (const width of [390, 700, 701, 800, 900, 901, 1000, 1001, 1150, 1151, 1440, 1440 / 2, 1280 / 2]) {
        await resize(width, height)
        await checkLayout(tab, width, theme, touch)
      }
    }
  }
  await resize(701)
  await evaluate('document.querySelector(".portal-nav a[href*=settings] > span").textContent = "Verwaltungseinstellungen"')
  await checkLayout(tab, 701, "dark", true)
  await resize(700)
  await drawer(tab)
  await resize(1440)
  for (const role of ["overview", "activity", "settings"]) await checkIcon(tab, role, ".portal-nav")
  for (const role of ["notifications", "search"]) await checkIcon(tab, role, ".portal-topbar")
  await click("[popovertarget=account-menu]")
  for (const role of appearance.order) await checkIcon(tab, role, ".appearance-icon")
  await choose("light")
  await checkLayout(tab, 1440, "light")
  await choose("dark")
  await scheme("light")
  await checkLayout(tab, 1440, "dark")
  await click(".portal-collapse")
  await checkLayout(tab, 1440, "dark", true, true)
  await evaluate("window.previousPage = true")
  await send("Page.reload")
  await wait('!window.previousPage && window.initial && document.querySelector(".portal-collapse")?.getAttribute("aria-expanded") === "false"')
  assert.deepEqual(await evaluate("window.initial"), ["dark", nav.railPx], "before first paint")
  for (const width of [390, 700, 701, 900, 901, 1440]) {
    await resize(width)
    await checkLayout(tab, width, "dark", true, true)
  }
  const other = await newTab()
  await other.resize(901)
  await other.visit(overview)
  await other.wait('document.querySelector(".portal-collapse").getAttribute("aria-expanded") === "false"')
  await checkLayout(other, 901, "dark", false, true)
  await click(".portal-collapse")
  await choose("system")
  await other.wait('!document.documentElement.dataset.nav && !document.documentElement.dataset.theme')
  await checkLayout(other, 901, "light")
  await click(".portal-collapse")
  await choose("dark")
  await other.wait('document.documentElement.dataset.nav === "rail" && document.documentElement.dataset.theme === "dark"')
  await checkLayout(other, 901, "dark", false, true)
  await send("Page.bringToFront")
  await send("Page.addScriptToEvaluateOnNewDocument", { source: 'Object.defineProperty(window, "localStorage", { get() { throw new DOMException("Blocked", "SecurityError") } })' })
  await visit(overview)
  await checkLayout(tab, 1440, "light", true)
  await choose("dark")
  await click(".portal-collapse")
  await checkLayout(tab, 1440, "dark", true, true)
  await checkFocus(tab)
  await visit("dashboard")
  for (const theme of ["light", "dark"]) {
    await scheme(theme)
    for (const width of [390, 700, 701, 900, 901, 1000, 1001, 1150, 1151, 1440]) {
      await resize(width)
      await checkLayout(tab, width, theme, true)
    }
  }
  await visit("admin-devices")
  assert.equal(await evaluate('parseFloat(getComputedStyle(document.querySelector(".ui-input")).borderRadius)'), controlRadiusPx, "input radius")
  await wait('[...document.querySelectorAll("button")].some(b => b.innerText.includes("Register device") && !b.disabled)')
  await evaluate('[...document.querySelectorAll("button")].find(b => b.innerText.includes("Register device")).click()')
  await wait('document.querySelector(".modal-title")')
  assert.equal(await evaluate('parseFloat(getComputedStyle(document.querySelector(".modal-title")).fontSize)'), type.referencePx.dialog)
  await checkIcon(tab, "close", ".modal-card")
  for (const width of [390, 700, 701, 900, 901, 1001, 1440]) {
    await resize(width)
    assert.ok(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), width + "px dialog overflow")
  }
  await other.send("Page.bringToFront")
  await other.resize(390)
  for (const page of ["admin-overview?role=operator", "admin-overview?customerId=cust-1", "dashboard"]) {
    await other.visit(page)
    await other.wait('document.querySelector("#attention")?.innerText.includes("Software updates need attention")')
    assert.ok(await other.evaluate('[...document.querySelectorAll(".overview-standing a")].every(a => a.ariaLabel && a.offsetHeight >= 44)'))
    assert.ok(await other.evaluate('!document.body.innerText.includes("Nothing needs your attention")'))
  }
  await other.visit("admin-billing?tab=usage&customerId=cust-1")
  assert.equal(await other.evaluate('document.querySelector(".portal-context").innerText'), "MSP settings · All customers")
  await other.visit("admin-billing?tab=invoices&view=history&customerId=cust-1")
  assert.ok(await other.evaluate('Boolean(document.querySelector(".portal-context button"))'), "Billed cost offers the customer selector")
  await other.visit("client-secrets?state=expired")
  assert.ok(await other.evaluate('!document.body.innerText.includes("Review client secrets")'))
  await other.visit("dashboard?state=error")
  await other.wait('document.querySelector("#attention li .is-error")')
  assert.ok(await other.evaluate('document.querySelector("#attention li:first-child .is-error") !== null'))
  await other.visit("access-requests?mode=stale")
  await other.wait('document.querySelector("tbody button[aria-haspopup=dialog]")')
  await other.evaluate('document.querySelector("tbody button[aria-haspopup=dialog]").click()')
  const approve = 'document.querySelector("dialog footer .ui-button-default")'
  await other.wait(approve + "?.disabled")
  assert.ok(await other.evaluate('document.querySelector("dialog footer").innerText.includes("Reject")'))
  await other.evaluate('document.querySelector("dialog input[name=role]").click()')
  assert.ok(await other.evaluate(approve + ".disabled"))
  await other.evaluate('document.querySelector("dialog input[name=account]").click()')
  await other.wait("!" + approve + ".disabled")
  await other.evaluate(approve + ".click()")
  await other.wait('document.querySelector("dialog[open]")?.innerText.includes("Another decision changed")')
  await checkSubscriptions(other)
  await checkInventory(other)
  await checkLongLists(other)
  await checkListActions(other)
  await checkRegistration(other)
  await checkAutopilotLists(other)
  await checkCustomerRequests(other)
  await checkChangeRequests(other)
  await checkRenewals(other)
  await checkApprovedVisible(other)
  await checkReopen(other)
  await checkRenewalPlanner(other)
  await checkReturnWindows(other)
  await checkCustomers(other)
  await checkCustomerTags(other)
  await checkBackdrop(other)
  await checkSeatComparison(other)
  await checkFavourites(other)
  await checkPartnerInvoices(other)
  await checkSecurityChecks(other)
  await checkConnectionStatus(other)
  await checkAccounting(other)
  await checkSettingsGuard(other)
  await checkQuotations(other)
  await checkRecurringSales(other)
  await checkDiscovery(other)
  await checkConnections(other)
  await checkCustomerApp(other)
  await checkAppReplacement(other)
  await checkRegistrationDialogs(other)
  await checkFirstRun(other)
  await send("Page.bringToFront")
  await visit("customer-devices?role=viewer")
  assert.equal(await evaluate('document.querySelectorAll(".portal-nav a[href*=admin], .portal-nav a[href*=settings]").length'), 0)
  await checkPortalSettings(tab)
  await visit("customer-devices?role=viewer")
  // The fixture has no session. Use the actual 401 from the local data route.
  const input = 'document.querySelector("input.ui-input")'
  await wait(input)
  await evaluate(input + '.focus()')
  await send("Input.insertText", { text: "unsaved filter" })
  await wait(input + '.value === "unsaved filter"')
  await evaluate('Promise.allSettled([fetch("/api/me"), fetch("/api/me")]).then(() => true)')
  await wait('document.querySelector(".session-ended[open]")')
  assert.equal(await evaluate('document.querySelectorAll(".session-ended[open]").length'), 1)
  assert.equal(await evaluate('document.querySelector(".session-ended p").innerText'), "Your sign-in has ended. Reload the page to continue. Copy anything you have typed first.")
  assert.equal(await evaluate(input + '.value'), "unsaved filter")
  await evaluate('document.querySelectorAll(".session-ended button")[1].click()')
  assert.equal(await evaluate('!document.querySelector(".session-ended[open]") && ' + input + '.value'), "unsaved filter")
  await evaluate('fetch("/api/me").catch(() => true)')
  await wait('document.querySelector(".session-ended[open]")')
  await evaluate('window.beforeReload = true; document.querySelector(".session-ended button").click()')
  await wait('!window.beforeReload && document.querySelector(".portal-nav") && !document.querySelector(".session-ended[open]")')
  // Simulate the proxy with a real local redirect or an HTML sign-in response.
  await send("Page.addScriptToEvaluateOnNewDocument", { source: `
    const originalFetch = window.fetch
    window.fetch = (input, init) => originalFetch(input === "/api/me?proxy" ? "/admin/orders" :
      input === "/api/me?html" ? "/login" : input, init)
  ` })
  for (const kind of ["proxy", "html"]) {
    await visit(overview)
    await evaluate(`fetch("/api/me?${kind}").catch(() => false)`)
    await wait('document.querySelector(".session-ended[open]")')
    assert.equal(await evaluate('document.querySelector(".session-ended button").innerText'), "Reload page")
  }
  // A change after the session has ended is answered like a read: the sign-in dialog opens and nothing is sent again.
  await visit(overview)
  await evaluate('fetch("/api/v1/admin/certificate/credentials", { method: "POST" }).catch(() => false)')
  await wait('document.querySelector(".session-ended[open]")')
  console.log("Console " + reference.version + " passed in Chrome")
})
