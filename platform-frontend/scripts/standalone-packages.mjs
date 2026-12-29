// Runs after npm run build, like console-access.mjs.
import assert from "node:assert/strict"
import fs from "node:fs"
import { test } from "node:test"

test("the server keeps no native image library, and every library it keeps has its license text", () => {
  const listed = new Set(fs.readFileSync(new URL("../public/third-party-licenses.txt", import.meta.url), "utf8").split("\n").map((line) => line.split(" | ")[0]))
  const modules = new URL("../.next/standalone/node_modules/", import.meta.url)
  const names = fs.readdirSync(modules).filter((name) => !name.startsWith(".")).flatMap((name) => name.startsWith("@")
    ? fs.readdirSync(new URL(name + "/", modules)).map((part) => `${name}/${part}`) : name)
  assert.ok(names.includes("next"))
  assert.deepEqual(names.filter((name) => !listed.has(name)), [])
  assert.deepEqual(names.filter((name) => name === "sharp" || name.startsWith("@img/")), [])
})
