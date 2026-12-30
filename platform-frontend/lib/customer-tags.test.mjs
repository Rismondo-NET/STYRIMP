import assert from "node:assert/strict"
import test from "node:test"
import { addTag, maxFilterTags, maxTagLength, normalizeTag, removeTag, sameTags, suggestTags, tagQuery } from "./customer-tags.ts"

test("a tag is trimmed, collapsed and limited like in the API", () => {
  assert.equal(normalizeTag("  Key    account ").tag, "Key account")
  assert.equal(normalizeTag("Cafe\u0301").tag, "Caf\u00e9")
  assert.equal(normalizeTag("a\u00a0\u2003b").tag, "a b")
  assert.equal(normalizeTag("x".repeat(32)).tag, "x".repeat(32))
  assert.equal(normalizeTag("😀".repeat(32)).tag, "😀".repeat(32))
  for (const bad of ["", "   ", "x".repeat(33), "😀".repeat(33), "a\tb", "a\nb", "a\u0000b", "a\u007fb", "a\u200bb", "a\u2028b", "\ud800"])
    assert.ok(normalizeTag(bad).error, JSON.stringify(bad))
})

test("adding keeps the order, refuses duplicates and the eleventh tag, and uses the spelling in use", () => {
  assert.deepEqual(addTag(["Gold"], "vip", ["VIP"]).tags, ["Gold", "VIP"])
  assert.deepEqual(addTag(["Gold"], "  new  tag ", []).tags, ["Gold", "new tag"])
  assert.match(addTag(["Gold"], "GOLD", []).error, /already on this customer/)
  const ten = Array.from({ length: 10 }, (_, index) => "t" + String(index).padStart(2, "0"))
  assert.match(addTag(ten, "more", []).error, /up to 10 tags/)
  assert.ok(addTag(ten.slice(1), "more", []).tags)
  assert.ok(addTag([], "a\tb", []).error)
})

test("removing a tag is the undo, and a set does not depend on case or order", () => {
  assert.deepEqual(removeTag(["a", "b"], "a"), ["b"])
  assert.ok(sameTags(["Vip", "a"], ["A", "vip"]))
  assert.ok(!sameTags(["a"], ["a", "b"]))
  // Like the API: both forms of the Greek sigma are one letter, and ß is not SS.
  assert.ok(sameTags(["ΟΔΟΣ"], ["οδος"]) && sameTags(["οδοσ"], ["οδος"]))
  assert.ok(!sameTags(["Straße"], ["STRASSE"]))
  for (const [a, b] of ["ᾀᾈ", "ᾳᾼ", "ῳῼ", "ɐⱯ", "𐐨𐐀"].map(pair => [...pair])) assert.ok(sameTags([a], [b]), a + b)
  assert.ok(!sameTags(["ß"], ["ẞ"]) && !sameTags(["ŉ"], ["N"]))
  assert.ok(!sameTags(["ı"], ["I"]) && !sameTags(["ſ"], ["S"]))
  assert.deepEqual(suggestTags([{ name: "ΟΔΟΣ", customers: 1 }], [], "οδος").map(t => t.name), ["ΟΔΟΣ"])
  // The cursor holds the name of the last customer: 256 Asian characters need about 2,250.
  // The longest possible filter still fits into the 8 KB request line, together with a long search.
  const longest = Array.from({ length: maxFilterTags }, (_, n) => String.fromCodePoint(0x1f600 + n).repeat(maxTagLength))
  const line = new URLSearchParams({ ...tagQuery(longest, true), search: "漢".repeat(256), cursor: "x".repeat(2400) }).toString()
  assert.ok(line.length < 7800, String(line.length))
})

test("suggestions leave out chosen tags and put names that start with the text first", () => {
  const all = [{ name: "Gold", customers: 1 }, { name: "Old account", customers: 5 }, { name: "Silver", customers: 9 }, { name: "VIP", customers: 3 }]
  assert.deepEqual(suggestTags(all, ["vip"], "").map(t => t.name), ["Silver", "Old account", "Gold"])
  assert.deepEqual(suggestTags(all, [], "OLD").map(t => t.name), ["Old account", "Gold"])
  assert.deepEqual(suggestTags(all, [], "zzz"), [])
  assert.equal(suggestTags(Array.from({ length: 20 }, (_, i) => ({ name: "n" + i, customers: 1 })), [], "").length, 8)
})

test("the filter is sent as a JSON list plus the flag for customers without tags", () => {
  assert.deepEqual(tagQuery([], false), {})
  assert.deepEqual(tagQuery(["a, b", 'c"d'], true), { tags: '["a, b","c\\"d"]', untagged: "true" })
})
