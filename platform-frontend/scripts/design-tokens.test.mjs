import assert from "node:assert/strict"
import fs from "node:fs"
import { test } from "node:test"

const css = fs.readFileSync(new URL("../app/globals.css", import.meta.url), "utf8")

function token(name, dark) {
  const value = css.match(new RegExp(`--${name}:\\s*([^;]+);`))?.[1]
  assert.ok(value, `Missing token ${name}`)
  const pair = value.match(/^light-dark\((#[\da-f]+), (#[\da-f]+)\)$/i)
  return pair ? pair[dark ? 2 : 1] : value
}

function luminance(hex) {
  const channels = Array.isArray(hex) ? hex : hex.slice(1).match(/../g).map(channel => parseInt(channel, 16))
  const rgb = channels.map(channel => {
    const value = channel / 255
    return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4
  })
  return rgb[0] * 0.2126 + rgb[1] * 0.7152 + rgb[2] * 0.0722
}

const tones = {
  success: ["success-foreground", "success-soft"],
  warning: ["pending-foreground", "pending-soft"],
  danger: ["destructive", "destructive-soft"],
  information: ["importing-foreground", "importing-soft"],
  neutral: ["coming-soon-foreground", "coming-soon-background"],
  group: ["group-tag-foreground", "group-tag-surface"],
  notice: ["console-warning-foreground", "console-warning-surface"],
}

const sidebarStates = { foreground: "#f5f7fa", muted: "#a9b9c7", active: "rgba(255, 255, 255, 0.08)", hover: "rgba(255, 255, 255, 0.05)" }
const sidebars = { console: sidebarStates, customer: sidebarStates }
const sidebarStops = ["start", "middle", "end"]

function channels(hex) {
  return hex.slice(1).match(/../g).map(channel => parseInt(channel, 16))
}

function overlay(rgba, background) {
  const [, red, green, blue, alpha] = rgba.match(/^rgba\((\d+), (\d+), (\d+), ([\d.]+)\)$/).map(Number)
  return [red, green, blue].map((channel, index) => channel * alpha + background[index] * (1 - alpha))
}

function colorContrast(foreground, background) {
  const values = [luminance(foreground), luminance(background)]
  return (Math.max(...values) + 0.05) / (Math.min(...values) + 0.05)
}

function contrast(foreground, background, dark) {
  return colorContrast(token(foreground, dark), token(background, dark))
}

function meets(foreground, background, dark, minimum) {
  const ratio = contrast(foreground, background, dark)
  assert.ok(ratio >= minimum, `${foreground} on ${background}: ${ratio.toFixed(2)}:1; requires ${minimum}:1`)
}

for (const dark of [false, true]) {
  for (const [tone, [foreground, background]] of Object.entries(tones)) {
    test(`${tone} badge text meets AA in ${dark ? "dark" : "light"} mode`, () => {
      const values = [luminance(token(foreground, dark)), luminance(token(background, dark))]
      const ratio = (Math.max(...values) + 0.05) / (Math.min(...values) + 0.05)
      assert.ok(ratio >= 4.5, `${tone} contrast is ${ratio.toFixed(2)}:1`)
    })
  }
  for (const background of ["background", "card", "muted-surface", "table-header-background", "surface-selected"]) {
    for (const foreground of ["foreground", "muted-foreground"]) {
      test(`${foreground} on ${background} meets AA in ${dark ? "dark" : "light"} mode`, () => meets(foreground, background, dark, 4.5))
    }
  }
  for (const background of ["background", "card", "muted-surface"]) {
    test(`input borders on ${background} meet 3:1 in ${dark ? "dark" : "light"} mode`, () => meets("input", background, dark, 3))
    test(`links on ${background} meet AA in ${dark ? "dark" : "light"} mode`, () => meets("primary-strong", background, dark, 4.5))
    test(`focus on ${background} meets 3:1 in ${dark ? "dark" : "light"} mode`, () => meets("ring", background, dark, 3))
  }
  test(`primary button text meets AA in ${dark ? "dark" : "light"} mode`, () => meets("primary-foreground", "primary", dark, 4.5))
  test(`primary button hover text meets AA in ${dark ? "dark" : "light"} mode`, () => meets("primary-foreground", "primary-hover", dark, 4.5))
  test(`destructive button text meets AA in ${dark ? "dark" : "light"} mode`, () => meets("destructive-foreground", "destructive-fill", dark, 4.5))
  test(`identity icons and initials meet AA in ${dark ? "dark" : "light"} mode`, () => meets("muted-foreground", "muted-surface", dark, 4.5))
  test(`non-status tag and selection tokens stay neutral in ${dark ? "dark" : "light"} mode`, () => {
    for (const name of ["group-tag-surface", "neutral-soft", "importing-soft", "coming-soon-background", "secondary", "surface-selected"]) {
      assert.equal(token(name, dark), token("muted-surface", dark), name)
    }
    for (const name of ["group-tag-foreground", "neutral-foreground", "importing-foreground", "coming-soon-foreground"]) {
      assert.equal(token(name, dark), token("muted-foreground", dark), name)
    }
  })
  for (const [area, palette] of Object.entries(sidebars)) {
    test(`${area} sidebar stays dark graphite with a trace of blue in ${dark ? "dark" : "light"} mode`, () => {
      for (const [role, value] of Object.entries(palette)) assert.equal(token(`${area}-sidebar-${role}`, dark), value)
      for (const stop of sidebarStops) assert.ok(luminance(token(`${area}-sidebar-${stop}`, dark)) < 0.03, stop)
      // Like VERNIMP: the tint is at the bottom in the dark theme and at the top in the light one.
      assert.equal(token(`${area}-sidebar-start`, dark), token(`${area}-sidebar-end`, !dark))
      assert.equal(luminance(token(`${area}-sidebar-end`, dark)) > luminance(token(`${area}-sidebar-start`, dark)), dark)
      assert.notEqual(token("console-sidebar-end", true), token("customer-sidebar-end", true))
    })
    for (const surface of ["base", "active", "hover"]) {
      for (const foreground of [`${area}-sidebar-foreground`, `${area}-sidebar-muted`, "sidebar-heading"]) {
        test(`${foreground} on ${area} ${surface} meets AA at both gradient stops and throughout in ${dark ? "dark" : "light"} mode`, () => {
          const stops = sidebarStops.map((stop) => channels(token(`${area}-sidebar-${stop}`, dark)))
          for (let step = 0; step <= 100; step++) {
            const [from, to, share] = step <= 50 ? [stops[0], stops[1], step / 50] : [stops[1], stops[2], (step - 50) / 50]
            const gradient = from.map((channel, index) => channel + (to[index] - channel) * share)
            const background = surface === "base" ? gradient : overlay(token(`${area}-sidebar-${surface}`, dark), gradient)
            const ratio = colorContrast(token(foreground, dark), background)
            assert.ok(ratio >= 4.5, `${foreground} on ${area} ${surface} at ${step}%: ${ratio.toFixed(2)}:1`)
            assert.ok(colorContrast(token("sidebar-heading", dark), background) >= 3, "White sidebar focus ring requires 3:1")
          }
        })
      }
    }
  }
}

test("customer sidebar maps every surface and text role to its own palette", () => {
  const declarations = css.match(/:where\(\.portal-shell-customer\) \.portal-sidebar\s*\{([^}]+)\}/)?.[1]
  assert.ok(declarations, "Missing customer sidebar palette override")
  for (const role of [...sidebarStops, "line", ...Object.keys(sidebarStates)]) {
    assert.match(declarations, new RegExp(`--console-sidebar-${role}:\\s*var\\(--customer-sidebar-${role}\\);`))
  }
  assert.doesNotMatch(declarations, /var\(--(?:card|foreground|muted-foreground|surface-selected|muted-surface)\)/)
  assert.match(css, /linear-gradient\(165deg in srgb, var\(--console-sidebar-start\), var\(--console-sidebar-middle\) 50%, var\(--console-sidebar-end\)\)/)
  assert.match(css, /\.portal-nav-link-active::before \{[^}]*background: var\(--brand-accent\)/)
})

test("blue accents outside sidebar surfaces are limited to primary buttons, links, navigation markers, tabs, switches and focus", () => {
  const permitted = /ui-button-default|license-console-primary-cta|summary-link|legal-link|overview-row-link|license-console-inline-link|portal-(?:sub)?nav-link-active|license-console-tab|autopilot-workspace-tab|focus|command-search:focus-within|command-result\[aria-selected="true"\]|console-skip-link|switch/
  for (const match of css.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    const [, selector, declarations] = match
    if (/var\(--(?:primary(?:-strong|-hover|-foreground)?|accent|ring)\)/.test(declarations)) {
      assert.match(selector.trim(), permitted, `Blue outside a permitted use: ${selector.trim()}`)
    }
  }
})

test("the design guide token table matches the operational palette", () => {
  const guide = fs.readFileSync(new URL("../../docs/DESIGN.md", import.meta.url), "utf8")
  const rows = [...guide.matchAll(/\| `--([\w-]+)` \| `([^`]+)` \| `([^`]+)` \|/g)]
  assert.ok(rows.length >= 40, "Operational token table is missing")
  for (const [, name, light, dark] of rows) {
    assert.equal(token(name, false), light, `${name} light documentation`)
    assert.equal(token(name, true), dark, `${name} dark documentation`)
  }
})

test("enabled switches use the primary fill and white thumb in both themes", () => {
  assert.match(css, /\.customers-switch:checked\s*\{[^}]*background: var\(--primary\);[^}]*border-color: var\(--primary\)/)
  assert.match(css, /\.customers-switch:checked::before\s*\{[^}]*background: var\(--primary-foreground\)/)
})

test("the product colour is Azure blue and stays readable as a mark on both sidebars", () => {
  assert.equal(token("primary", false), "#0078d4")
  assert.equal(token("brand-accent", false), "#0078d4")
  for (const area of ["console", "customer"]) {
    for (const stop of sidebarStops) {
      const ratio = contrast("brand-accent", `${area}-sidebar-${stop}`, true)
      assert.ok(ratio >= 3, `brand-accent on ${area} ${stop}: ${ratio.toFixed(2)}:1; graphics and large text need 3:1`)
    }
  }
})

for (const dark of [false, true]) {
  for (const state of ["success-foreground", "pending-foreground", "destructive"]) {
    test(`${state} icons and text are readable on panels in ${dark ? "dark" : "light"} mode`, () => meets(state, "card", dark, 4.5))
  }
}

for (const dark of [false, true]) {
  test(`sign-in brand and button meet contrast in ${dark ? "dark" : "light"} mode`, () => {
    meets("brand-accent", "background", dark, 3)
    meets("brand-graphite", "brand-white", dark, 4.5)
  })
}

test("shared console spacing, typography and shape map to local tokens", () => {
  const reference = JSON.parse(fs.readFileSync(new URL("../../tools/console-reference.json", import.meta.url)))
  for (const px of reference.spacingPx) assert.equal(token("space-" + px / 4), px + "px")
  assert.equal(token("radius"), reference.controlRadiusPx + "px")
  assert.equal(token("line-height-body"), String(reference.type.bodyLineHeight))
  assert.deepEqual(["regular", "medium", "semibold"].map(name => Number(token("weight-" + name))), reference.type.weights)
})
