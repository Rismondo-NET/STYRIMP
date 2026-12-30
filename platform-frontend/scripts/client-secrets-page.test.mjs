import assert from "node:assert/strict"
import fs from "node:fs"
import { createRequire } from "node:module"
import { test } from "node:test"
import vm from "node:vm"
import ts from "typescript"
import { buildClientSecretsFixture } from "../components/preview/client-secrets-request.ts"
import * as presentation from "../lib/client-secrets/presentation.ts"

const require = createRequire(import.meta.url)
const filename = new URL("../components/client-secrets/ClientSecretsPage.tsx", import.meta.url)
const { outputText } = ts.transpileModule(fs.readFileSync(filename, "utf8"), {
  compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX },
})

function descendants(element) {
  if (!element || typeof element !== "object") return []
  return [element, ...[element.props?.children, element.props?.footer].flat(Infinity).flatMap(descendants)]
}

function pageHarness(request, button = "Replace secret for STYRIMP - MSP", state) {
  const states = []
  let hook = 0
  const exports = {}
  vm.runInNewContext(outputText, {
    exports, fetch: request, Date, process: { env: {} },
    FormData: class {
      constructor(form) { this.form = form }
      get(name) { return this.form.fields[name] }
    },
    require(name) {
      if (name === "@/lib/source") return require("../lib/source.ts")
      if (name === "@/lib/navigation") return require("../lib/navigation.ts")
      if (name === "./AppReplacementDialog" || name === "./RegistrationGuide") return { __esModule: true, default: () => null }
      if (name === "@tanstack/react-query") return { useQueryClient: () => ({}) }
      if (name === "react") return {
        useState(initial) {
          const index = hook++
          if (!(index in states)) states[index] = initial
          return [states[index], value => { states[index] = value }]
        },
      }
      if (name === "next/navigation") return { useRouter: () => ({ refresh() {} }) }
      if (name === "@/lib/datetime") return require("../lib/datetime.ts")
      if (name === "@/lib/client-secrets/presentation") return presentation
      if (name === "@/types/client-secrets") return require("../types/client-secrets.ts")
      if (name.startsWith("@/components/ui/")) {
        const component = () => null
        return { __esModule: true, default: component, Button: component, Input: component, Badge: component }
      }
      return require(name)
    },
  }, { filename: filename.pathname })
  const initialStatus = buildClientSecretsFixture(state)
  const render = () => {
    hook = 0
    return descendants(exports.default({ initialStatus, request, preview: true }))
  }
  render().find(item => item.props?.["aria-label"] === button).props.onClick()
  const form = {
    fields: { replacement: "", expiry: "01.01.2030" },
    resets: 0,
    reset() { this.fields = { replacement: "", expiry: "" }; this.resets++ },
  }
  return {
    render, form,
    input(value) {
      form.fields.replacement = value
      render().find(item => item.props?.name === "replacement").props.onChange({ target: { value } })
    },
    async submit() {
      render().find(item => item.props?.id === "replace-client-secret").props.onSubmit({ preventDefault() {}, currentTarget: form })
      await new Promise(resolve => setImmediate(resolve))
    },
  }
}

test("replacement submits a trimmed value and clears the write-only fields", async () => {
  const calls = []
  const page = pageHarness(async (url, init) => {
    calls.push({ url, body: JSON.parse(init.body) })
    return Response.json(buildClientSecretsFixture())
  })
  page.input(" \t synthetic~value.with+punc \n ")
  await page.submit()
  assert.equal(calls.length, 1)
  assert.equal(calls[0].url, "/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET")
  assert.equal(calls[0].body.value, "synthetic~value.with+punc")
  assert.equal(calls[0].body.expiresAt, "2030-01-01T22:59:59.999Z")
  assert.equal(calls[0].body.expectedRevision, "preview-revision-1")
  assert.equal(page.form.fields.replacement, "")
  assert.equal(page.render().some(item => item.props?.id === "replace-client-secret"), false)
})

test("GUID pastes show the warning and block both the button and direct form submission until changed", async () => {
  let calls = 0
  const page = pageHarness(async () => { calls++; return Response.json(buildClientSecretsFixture()) })
  page.input(" 00000000-0000-0000-0000-000000000001 ")
  assert.equal(page.render().find(item => item.props?.form === "replace-client-secret").props.disabled, true)
  assert.equal(page.render().find(item => item.props?.name === "replacement").props["aria-invalid"], true)
  assert.equal(page.render().find(item => item.props?.role === "alert").props.children, "This looks like a Secret ID. Paste the secret Value instead.")
  await page.submit()
  assert.equal(calls, 0)
  page.input("synthetic-preview-value")
  assert.equal(page.render().some(item => item.props?.role === "alert"), false)
  assert.equal(page.render().find(item => item.props?.form === "replace-client-secret").props.disabled, false)
  await page.submit()
  assert.equal(calls, 1)
})

test("whitespace-only pastes fail locally and clear fields without submitting", async () => {
  let calls = 0
  const page = pageHarness(async () => { calls++; return Response.json(buildClientSecretsFixture()) })
  page.input(" \t\n ")
  await page.submit()
  assert.equal(calls, 0)
  assert.equal(page.form.fields.replacement, "")
  assert.match(page.render().find(item => item.props?.role === "alert").props.children, /expiry date in the future/)
})

test("a rejected replacement clears fields and displays only the API's safe message", async () => {
  const message = "This client secret has expired in Entra. Create a new secret and paste its Value."
  const page = pageHarness(async () => Response.json({ message }, { status: 400 }))
  page.input("synthetic-preview-value")
  await page.submit()
  assert.equal(page.form.fields.replacement, "")
  assert.equal(page.render().find(item => item.props?.role === "alert").props.children, message)
})

test("customer app links to setup and removal uses the independent revision", async () => {
  const page = pageHarness(async () => Response.json(buildClientSecretsFixture()))
  assert.ok(page.render().some(item => item.props?.children === "Set up customer app" && item.props.href === "/preview/customer-sign-in"))
  const calls = []
  const configured = pageHarness(async (url, init) => {
    calls.push({ url, body: JSON.parse(init.body) })
    return Response.json(buildClientSecretsFixture())
  }, "Remove app for STYRIMP - Customer Portal", "configured")
  assert.ok(configured.render().some(item => String(item.props?.children).includes("approvals and roles")))
  await configured.submit()
  assert.deepEqual(calls, [{ url: "/api/v1/admin/client-secrets/CUSTOMER_PORTAL_CLIENT_SECRET/installation",
    body: { expectedRevision: "preview-customer-1" } }])
  const damaged = pageHarness(async () => Response.json(buildClientSecretsFixture()), "Remove app for STYRIMP - Customer Portal", "unreadable")
  assert.ok(damaged.render().some(item => String(item.props?.children).includes("Staff and Partner Center secrets stay unchanged")))
  assert.equal(damaged.render().some(item => item.props?.["aria-label"] === "Replace app for STYRIMP - Customer Portal"), false)
})

test("customer rotation retains its client ID and never sends an editable replacement ID", async () => {
  const initial = buildClientSecretsFixture("configured")
  let id
  const page = pageHarness(async (_, init) => {
    id = JSON.parse(init.body).clientId
    return Response.json(initial)
  }, "Replace secret for STYRIMP - Customer Portal", "configured")
  assert.equal(page.render().some(item => item.props?.name === "clientId"), false)
  page.input("synthetic-value")
  await page.submit()
  assert.equal(id, initial.credentials[2].clientId)
})

test("manual checks and installation expiry records send only their allowed fields", async () => {
  for (const [action, fields] of [["Check secret", ["expectedRevision"]], ["Record expiry date", ["expectedRevision", "expiresAt"]]]) {
    let keys
    const page = pageHarness(async (_, init) => {
      keys = Object.keys(JSON.parse(init.body))
      return Response.json(buildClientSecretsFixture())
    }, action + " for STYRIMP - MSP")
    page.form.fields.expiry = "01.01.2020"
    await page.submit()
    assert.deepEqual(keys, fields)
  }
})

test("an older staff session explains its missing sign-in time and staff fallback keeps the app", () => {
  const page = pageHarness(async () => Response.json(buildClientSecretsFixture()))
  const labels = page.render().map(item => item.props?.children)
  assert.ok(labels.includes("Your current sign-in"))
  assert.ok(labels.includes("Before this version was installed"))
  assert.ok(labels.some(label => typeof label === "string" && label.startsWith("Use installation secret brings back the installation secret")))
})

test("MSP impact separates restricted records and explains how new app roles affect them", async () => {
  const { renderToStaticMarkup } = await import("react-dom/server")
  const source = new URL("../components/client-secrets/AppReplacementDialog.tsx", import.meta.url)
  const { outputText } = ts.transpileModule(fs.readFileSync(source, "utf8"), {
    compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX },
  })
  const exports = {}
  let impact
  vm.runInNewContext(outputText, {
    exports, window: { location: { host: "console.example.test" } },
    require(name) {
      if (name === "react") return {
        useEffect() {}, useRef: () => ({}), useState: initial => [initial === undefined ? impact : initial, () => {}],
      }
      if (name === "@/lib/datetime") return require("../lib/datetime.ts")
      if (name === "@/lib/client-secrets/presentation") return presentation
      if (name === "@/types/client-secrets") return require("../types/client-secrets.ts")
      if (name === "./RegistrationGuide") return { Checker: () => null }
      if (name.endsWith(".module.css")) return { default: {} }
      if (name.startsWith("@/components/ui/")) return { default: "div", Button: "button", Input: "input" }
      return require(name)
    },
  })
  function render(key = "AZURE_AD_CLIENT_SECRET") {
    const app = { key, replacement: { preparedId: "next" } }
    return renderToStaticMarkup(exports.default({ app, redirects: [] }).props.children)
  }
  impact = { customers: 0, staff: 1, legacyStaff: ["Eligible member"] }
  assert.doesNotMatch(render(), /Restricted or customer-linked/)
  impact.restrictedLegacyStaff = ["Restricted member", "Linked member"]
  const html = render()
  assert.match(html, /Eligible member.*Restricted or customer-linked records \(2\)/)
  assert.match(html, /staff role on the new app get a new staff record.*old restriction does not carry over/)
  assert.match(html, /<li>Restricted member<\/li><li>Linked member<\/li>/)
  assert.doesNotMatch(render("CUSTOMER_PORTAL_CLIENT_SECRET"), /Restricted member|Linked member/)
})

test("setup reuses the MSP directory and offers expiry dates after sign-in or with --advanced", async () => {
  const { renderToStaticMarkup } = await import("react-dom/server")
  const source = new URL("../components/client-secrets/RegistrationGuide.tsx", import.meta.url)
  const { outputText } = ts.transpileModule(fs.readFileSync(source, "utf8"), {
    compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX },
  })
  const exports = {}
  vm.runInNewContext(outputText, {
    exports, process: { env: { STYRIMP_VERSION: "1.2.3" } },
    require(name) {
      if (name === "@/lib/source") return require("../lib/source.ts")
      if (name === "react") return { useState: initial => [initial ?? "guide", () => {}] }
      if (name === "@/types/client-secrets") return require("../types/client-secrets.ts")
      if (name === "./CopyManifest") return { __esModule: true, default: () => null }
      if (name === "@/lib/client-secrets/manifest") return require("../lib/client-secrets/manifest.ts")
      if (name === "@/components/inventory/InventoryTable") return { CopyValue: () => null }
      if (name.startsWith("@/components/") || name.endsWith(".module.css")) return { default: {}, Button: "button" }
      return require(name)
    },
  })
  const [staff, partner, customer] = buildClientSecretsFixture().credentials.map(app => {
    const guide = exports.default({ app, redirects: [], missingHosts: [] })
    const steps = descendants(guide).find(item => item.props?.steps).props.steps
    const instructions = steps.map(step => renderToStaticMarkup(step.content)).join("")
    assert.match(instructions, /APP-REGISTRATION.md#clean-up-an-existing-app/)
    if (app.key === "PARTNER_CENTER_CLIENT_SECRET")
      assert.match(instructions, /Grant admin consent applies the whole list and removes unlisted tenant-wide grants/)
    else assert.match(instructions, /does not use User\.Read.*Review any extra entries.*existing app, follow/)
    return renderToStaticMarkup(steps.at(-1).content)
  })
  assert.match(staff, /tenant ID, client ID and Value in the installer/)
  assert.match(partner, /App ID and Key.*reuses the MSP directory/)
  for (const step of [staff, partner]) assert.match(step, /After signing in.*Record expiry date.*--advanced/)
  assert.doesNotMatch(customer, /--advanced/)
})
