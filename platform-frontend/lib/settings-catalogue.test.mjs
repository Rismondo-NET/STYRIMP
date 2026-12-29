import assert from "node:assert/strict"
import test from "node:test"
import { buildLinks } from "./navigation.ts"
import { filterSettings, settingGroup, settingGroups, settingLink } from "./settings-catalogue.ts"

const items = settingGroups.flatMap(group => group.items)

test("every setting is listed once and leads to its own page under Settings", () => {
  for (const preview of [false, true]) {
    const links = items.map(item => settingLink(buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview }), item.key))
    assert.equal(new Set(links).size, items.length)
    for (const link of links) assert.ok(link.startsWith(preview ? "/preview/" : "/admin/settings/"), link)
  }
})

test("settings are found by group, name and description", () => {
  assert.deepEqual(filterSettings("mail").flatMap(group => group.items.map(item => item.key)), ["notifications"])
  assert.deepEqual(filterSettings("pricing").map(group => group.label), ["Pricing"])
  assert.equal(filterSettings("").flatMap(group => group.items).length, items.length)
  assert.deepEqual(filterSettings("nothing like this"), [])
  assert.equal(settingGroup("api").label, "Access")
  assert.equal(settingGroup("flytimp").label, "Integrations")
  assert.equal(filterSettings("software deployment")[0].items[0].key, "flytimp")
})
