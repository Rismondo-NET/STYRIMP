import assert from "node:assert/strict"
import fs from "node:fs"
import { test } from "node:test"

const read = (path) => fs.readFileSync(new URL(path, import.meta.url), "utf8")
const listed = new Set(read("../public/third-party-licenses.txt").split("\n").map((line) => line.split(" | ")[0]))

test("every library in the web image has its license text", () => {
  const packages = Object.entries(JSON.parse(read("../package-lock.json")).packages)
  const shipped = packages.filter(([key, entry]) => key && !entry.dev && !entry.optional && !entry.devOptional).map(([key]) => key.split("node_modules/").at(-1))
  assert.ok(shipped.length > 20)
  assert.deepEqual(shipped.filter((name) => !listed.has(name)), [], "Run python3 tools/licenses.py")
})

test("every numbered license text is present", () => {
  const text = read("../public/third-party-licenses.txt")
  const used = [...text.matchAll(/^\S.* \| .+ \| ([\d, ]+)$/gm)].flatMap((row) => row[1].split(", "))
  assert.ok(used.length > 100)
  for (const number of new Set(used)) assert.match(text, new RegExp(`\\n=+\\nText ${number}\\n=+\\n\\n *\\S`))
})
