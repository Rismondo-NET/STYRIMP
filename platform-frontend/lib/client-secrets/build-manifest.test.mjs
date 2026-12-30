import { test } from "node:test"
import assert from "node:assert/strict"
import { execFileSync } from "node:child_process"
import { customerRedirects } from "../general-settings.ts"
import { buildManifest, checkManifest, manifestBlocked } from "./manifest.ts"

const staff = "AZURE_AD_CLIENT_SECRET"
const customer = "CUSTOMER_PORTAL_CLIENT_SECRET"
const partner = "PARTNER_CENTER_CLIENT_SECRET"
const clientId = "11111111-1111-4111-8111-11111111111a"
const callback = "https://console.example.com/api/auth/callback/azure-ad"
const layouts = [false, true].flatMap(external => [false, true].map(portal => ({
  consoleAddress: "https://console.example.com" + (external ? ":8443" : ""),
  values: { externalHostname: external ? "access.example.com" : "", customerHostname: portal ? "portal.example.com" : "" },
}))).concat({ consoleAddress: "https://Console.Example.com:8443", values: { externalHostname: "Access.Example.com", customerHostname: "Portal.EXAMPLE.com" } })

test("the installer and console produce byte-identical blocks for every host layout", async () => {
  const cases = layouts.flatMap(layout => [staff, customer].map(key => ({ layout, key, clientId })))
  const result = execFileSync("python3", ["-B", "-c", `
import json, sys
from urllib.parse import urlsplit
import questions as q
blocks = []
for case in json.load(sys.stdin):
    layout = case["layout"]
    url = urlsplit(layout["consoleAddress"])
    answers = {q.HOST: url.netloc.partition(":")[0], q.HTTPS: str(url.port or 443),
               q.EXTERNAL: layout["values"]["externalHostname"], q.CUSTOMER: layout["values"]["customerHostname"]}
    key = case["key"].replace("_SECRET", "_ID")
    blocks.append(q.build_manifest(key, case["clientId"], answers))
print(json.dumps(blocks))
`], { cwd: new URL("../../../deploy/", import.meta.url), input: JSON.stringify(cases), encoding: "utf8" })
  const expected = JSON.parse(result)
  for (const [index, { key, layout }] of cases.entries()) {
    const redirects = customerRedirects(layout, key !== customer)
    const blocks = await buildManifest(key, clientId.toUpperCase(), redirects)
    assert.deepEqual(blocks, expected[index])
    for (const block of blocks) {
      assert.doesNotMatch(block, /secret|password|credential|privateKey|"key|tenantId|preAuthorizedApplications/i)
      assert.equal(JSON.parse(block).appId, clientId)
    }
    const final = JSON.parse(blocks.at(-1))
    const report = checkManifest(blocks.at(-1), { key, clientId }, redirects)
    assert.equal(report.error ?? report.warning ?? report.incomplete, undefined)
    assert.deepEqual(report.rows.filter(row => !["matches", "separate"].includes(row.level)), [])
    assert.equal(blocks.length, 2)
    const { requiredResourceAccess, ...first } = final
    assert.deepEqual(JSON.parse(blocks[0]), first)
    assert.deepEqual(first.web.redirectUris, redirects)
    assert.ok(redirects.every(uri => uri === uri.toLowerCase()))
    assert.deepEqual(first.optionalClaims.accessToken.map(item => item.name), key === staff ? ["acct"] : ["acct", "amr", "email"])
    assert.equal(requiredResourceAccess[0].resourceAccess.length, 4)
    assert.equal(requiredResourceAccess[1].resourceAccess[0].id, first.api.oauth2PermissionScopes[0].id)
  }
})

test("role and scope GUIDs are unique, stable across host edits and specific to the new app", async () => {
  async function ids(client, url) {
    const app = JSON.parse((await buildManifest(staff, client, [url]))[0])
    return [...app.appRoles, ...app.api.oauth2PermissionScopes].map(item => item.id)
  }
  const first = await ids(clientId, callback)
  assert.equal(new Set(first).size, 3)
  for (const id of first) assert.match(id, /^[a-f0-9]{8}-[a-f0-9]{4}-5[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/)
  assert.deepEqual(first, await ids(clientId, callback.replace("console", "staff")))
  assert.equal(new Set([...first, ...await ids(clientId.replace("a", "b"), callback)]).size, 6)
})

test("reject malformed inputs before generating any block", async () => {
  for (const key of [staff, customer]) {
    for (const id of ["", "invalid", "00000000-0000-0000-0000-000000000000", clientId + "a"])
      await assert.rejects(buildManifest(key, id, [callback]), /Application .* ID .*GUID/)
  }
  for (const urls of [[], [callback, callback], [callback + "/"], [callback.replace("https", "http")],
    ...["user@host", "bad host", "*", "localhost", "-bad.example.com", "127.0.0.1", "host.example.com:65536",
      "host.example.com:0", "host.example.com/../", "host.example.com?x"].map(host => [callback.replace("console.example.com", host)])])
    await assert.rejects(buildManifest(staff, clientId, urls), /HTTPS callback addresses/)
  await assert.rejects(buildManifest(customer, clientId, [callback]), /HTTPS callback addresses/)
  await assert.rejects(buildManifest(partner, clientId, [callback]), /Create this app in Partner Center/)
})

test("no manifest for an app in use, or while the saved apps cannot be read", async () => {
  const app = (key, changes) => ({ key, clientId: null, configured: false, replacement: null, ...changes })
  const id = n => `11111111-1111-4111-8111-11111111111${n}`
  const apps = [app(staff, { clientId: id(1), configured: true, replacement: { state: "prepared", preparedId: id(2) } }),
    app(partner, { clientId: id(3), configured: true, replacement: { state: "active", previousId: id("A") } }), app(customer)]
  for (const used of [id(1), id(2), id(3), id("a")])
    for (const key of [staff, customer]) assert.match(manifestBlocked(` ${used} `, key, apps), /already uses this app/)
  assert.equal(manifestBlocked(id(4), customer, apps), null)
  for (const changes of [{ unreadable: true }, { configured: true }, { replacement: { state: "unreadable" } }, { replacement: { state: "active", originalUnreadable: true } }])
    assert.match(manifestBlocked(id(4), staff, [apps[0], app(partner, changes), apps[2]]), /cannot be read/)
  const long = `https://${Array(4).fill("a".repeat(56)).join(".")}/api/auth/callback/azure-ad`
  await assert.rejects(buildManifest(staff, clientId, [long]), /256 characters/)
})
