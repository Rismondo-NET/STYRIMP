// Opens the console with fictional data. No tenant, API or database is involved and nothing is saved.
import { spawn } from "node:child_process"
import { createRequire } from "node:module"

const port = process.env.PORT || "3000"
if (!/^\d{2,5}$/.test(port)) throw new Error("PORT must be a number.")
const placeholder = "demo-placeholder"
const next = createRequire(import.meta.url).resolve("next/dist/bin/next")

console.log(`STYRIMP demo with fictional data
  Partner console   http://127.0.0.1:${port}/preview/admin-overview
  Azure costs       http://127.0.0.1:${port}/preview/admin-billing?tab=azure
  Azure sync        http://127.0.0.1:${port}/preview/admin-billing?tab=usage
  Microsoft invoices http://127.0.0.1:${port}/preview/admin-billing?tab=invoices
  Billed cost       http://127.0.0.1:${port}/preview/admin-billing?tab=invoices&view=history
  Customers         http://127.0.0.1:${port}/preview/customers?state=gallery
  Quotations        http://127.0.0.1:${port}/preview/admin-billing?tab=quotations
  Customer invoices http://127.0.0.1:${port}/preview/admin-billing?tab=customer-invoices
  Accounting setup  http://127.0.0.1:${port}/preview/accounting
  App registrations http://127.0.0.1:${port}/preview/client-secrets?state=configured
  Change requests   http://127.0.0.1:${port}/preview/admin-change-requests
  Customer portal   http://127.0.0.1:${port}/preview/dashboard
  License shop      http://127.0.0.1:${port}/preview/customer-licenses
  Customer quotations http://127.0.0.1:${port}/preview/customer-quotations
  Sign-in page      http://127.0.0.1:${port}/preview/login
Stop it with Ctrl+C.`)
const server = spawn(process.execPath, [next, "dev", "--hostname", "127.0.0.1", "--port", port], {
  stdio: "inherit",
  env: { ...process.env, STYRIMP_PREVIEW_FIXTURES: "1", NEXT_TELEMETRY_DISABLED: "1", NEXTAUTH_URL: `http://127.0.0.1:${port}`,
    AZURE_AD_TENANT_ID: placeholder, AZURE_AD_CLIENT_ID: placeholder, AZURE_AD_CLIENT_SECRET: placeholder, AUTH_SECRET: placeholder },
})
for (const signal of ["SIGINT", "SIGTERM"]) process.on(signal, () => server.kill(signal))
server.on("exit", code => process.exit(code ?? 0))
