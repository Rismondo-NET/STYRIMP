// Takes the pictures of the guides from the demo, light and dark.
//   npm run demo            in platform-frontend, in another terminal
//   PLAYWRIGHT=/path/to/node_modules node tools/screenshots.mjs [http://127.0.0.1:3000]
// Playwright is not a dependency of STYRIMP. It uses the installed Chrome.
import { createRequire } from "node:module"
import { fileURLToPath } from "node:url"

const { chromium } = createRequire(`${process.env.PLAYWRIGHT || process.cwd()}/`)("playwright")
const base = new URL("/preview/", process.argv[2] || "http://127.0.0.1:3000")
const folder = fileURLToPath(new URL("../docs/images/", import.meta.url))
// A page is a path in the demo, or { path, height, layout, optional }.
//   height    taller picture for a page whose point is lower down
//   layout    columns of a list, saved the way the console saves them in the browser
//   optional  skip the picture while the page does not exist in this build
const customerColumns = { key: "styrimp:inventory:customers:user-preview-admin", value: { keys: ["customer", "status", "devices", "access", "tags"], widths: {}, height: 56 } }
const pages = {
  "sign-in": "login", overview: "admin-overview", customers: { path: "customers?state=gallery", layout: customerColumns },
  subscriptions: "customer-licenses?tab=subscriptions", "license-shop": "customer-licenses",
  "price-lists": "price-lists", orders: "admin-orders", quotations: "admin-billing?tab=quotations",
  "customer-invoices": "admin-billing?tab=customer-invoices", accounting: "accounting",
  "billed-cost": { path: "admin-billing?tab=invoices&view=history", height: 1420 }, backups: "backups",
  "app-registrations": "client-secrets?state=configured",
  "security-checks": { path: "security-checks", optional: true },
}
const browser = await chromium.launch({ channel: "chrome" })
await Promise.all(["light", "dark"].map(async colorScheme => {
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 }, colorScheme, reducedMotion: "reduce" })
  for (const [name, entry] of Object.entries(pages)) {
    const { path, height = 800, layout, optional } = typeof entry === "string" ? { path: entry } : entry
    const page = await context.newPage()
    await page.setViewportSize({ width: 1280, height })
    if (layout) await page.addInitScript(({ key, value }) => localStorage.setItem(key, JSON.stringify(value)), layout)
    const response = await page.goto(new URL(path, base).href, { waitUntil: "load" })
    if (optional && response.status() === 404) { console.log(`${path} does not exist in this build, no picture`); await page.close(); continue }
    if (response.status() !== 200) throw new Error(`${path} answered ${response.status()}`)
    await page.addStyleTag({ content: "nextjs-portal { display: none }" })
    await page.evaluate(() => document.fonts.ready)
    await page.waitForTimeout(700)
    await page.screenshot({ path: `${folder}${name}-${colorScheme}.png` })
    await page.close()
  }
}))
await browser.close()
