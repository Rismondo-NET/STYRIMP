// Takes the pictures of the guides from the demo, light and dark.
//   npm run demo            in platform-frontend, in another terminal
//   PLAYWRIGHT=/path/to/node_modules node tools/screenshots.mjs [http://127.0.0.1:3000]
// Playwright is not a dependency of STYRIMP. It uses the installed Chrome.
import { createRequire } from "node:module"
import { fileURLToPath } from "node:url"

const { chromium } = createRequire(`${process.env.PLAYWRIGHT || process.cwd()}/`)("playwright")
const base = new URL("/preview/", process.argv[2] || "http://127.0.0.1:3000")
const folder = fileURLToPath(new URL("../docs/images/", import.meta.url))
const pages = {
  "sign-in": "login", overview: "admin-overview", customers: "customers", subscriptions: "customer-licenses?tab=subscriptions",
  "price-lists": "price-lists", orders: "admin-orders", backups: "backups",
  "app-registrations": "client-secrets?state=configured",
}
const browser = await chromium.launch({ channel: "chrome" })
await Promise.all(["light", "dark"].map(async colorScheme => {
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 }, colorScheme, reducedMotion: "reduce" })
  for (const [name, path] of Object.entries(pages)) {
    const page = await context.newPage()
    const response = await page.goto(new URL(path, base).href, { waitUntil: "load" })
    if (response.status() !== 200) throw new Error(`${path} answered ${response.status()}`)
    await page.addStyleTag({ content: "nextjs-portal { display: none }" })
    await page.evaluate(() => document.fonts.ready)
    await page.waitForTimeout(700)
    await page.screenshot({ path: `${folder}${name}-${colorScheme}.png` })
    await page.close()
  }
}))
await browser.close()
