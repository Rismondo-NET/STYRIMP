import test from "node:test"
import assert from "node:assert/strict"
import { fitColumns, moveColumn, pageSize, parseLayout, rowSubjects, sortRows, statusCategories } from "./inventory-table.ts"

test("row actions distinguish equal subjects and keep unique names short", () => {
  const rows = [{ title: "Teams" }, { title: "Azure plan" }, { title: "Teams" }]
  const subject = rowSubjects(rows, row => row.title)
  assert.deepEqual(rows.map(row => subject(row)), ["Teams, row 2", "Azure plan", "Teams, row 4"])
  // A sorted or partly rendered table passes the aria-rowindex it shows.
  assert.equal(subject(rows[0], 128), "Teams, row 128")
  assert.equal(subject(rows[1], 128), "Azure plan")
  assert.equal(subject({ title: "Linked order" }), "Linked order")
})

const columns = ["name", "status", "id"].map((key, i) => ({ key, width: 300 - i * 100, min: 80, max: 400 }))
const defaults = { keys: ["name", "status"], widths: {}, height: 56 }

test("fits the identity even on phones, folds labelled columns in order and shares spare width", () => {
  const phone = fitColumns(columns, {}, 190)
  assert.deepEqual(phone.visible, [{ column: columns[0], width: 190 }])
  assert.deepEqual(phone.folded, columns.slice(1))
  // The narrow last column would fit, but must not overtake the folded one.
  assert.deepEqual(fitColumns(columns, {}, 400).folded, [columns[1], columns[2]])
  assert.deepEqual(fitColumns(columns, {}, 900).visible.map(v => v.width), [400, 300, 200])
  assert.deepEqual(fitColumns(columns, { status: 150 }, 651).visible.map(v => v.width), [350, 150, 151])
})

test("reordering never moves the pinned column or mutates the original", () => {
  const keys = columns.map(c => c.key)
  assert.deepEqual(moveColumn(keys, 2, 1), ["name", "id", "status"])
  for (const [from, to] of [[0, 1], [1, 0], [1, 3], [3, 1]]) assert.equal(moveColumn(keys, from, to), keys)
  assert.deepEqual(keys, ["name", "status", "id"])
})

test("validates stored preferences against the current columns and limits", () => {
  const layout = { keys: ["name", "id"], widths: { name: 350 }, height: 64 }
  assert.deepEqual(parseLayout(JSON.stringify(layout), columns, defaults), layout)
  for (const patch of [{ keys: [] }, { keys: ["id"] }, { keys: ["name", "name"] }, { keys: ["name", "old"] },
    { widths: [] }, { widths: { old: 90 } }, { widths: { name: 401 } }, { widths: { id: 79 } }, { height: 50 }]) {
    assert.equal(parseLayout(JSON.stringify({ ...layout, ...patch }), columns, defaults), defaults)
  }
  for (const raw of [null, "{", "null"]) assert.equal(parseLayout(raw, columns, defaults), defaults)
})

test("sorts the entire result stably before paging, with missing values last in either direction", () => {
  const rows = Array.from({ length: 120 }, (_, i) => i)
  assert.equal(pageSize, 50)
  assert.equal(sortRows(rows, n => n, true).slice(0, pageSize)[0], 119)
  const values = [null, "a10", "", "a2", "A2", undefined]
  assert.deepEqual(sortRows(values, v => v, false), ["a2", "A2", "a10", null, "", undefined])
  assert.deepEqual(sortRows(values, v => v, true), ["a10", "a2", "A2", null, "", undefined])
})

test("status counts follow other filters, preserve order and drop absent categories", () => {
  const all = ["Active", "Suspended", "Pending", "Active"]
  const matching = all.slice(1)
  const result = statusCategories(all, matching, row => row, "Pending")
  assert.deepEqual(result.rows, ["Pending"])
  assert.deepEqual(result.counts, { "": 3, Active: 1, Suspended: 1, Pending: 1 })
  const changed = statusCategories(all, ["Active"], row => row, "Suspended")
  assert.deepEqual(changed.rows, [])
  assert.equal(changed.counts.Suspended, 0)
  assert.deepEqual(statusCategories(matching, matching, row => row, "Deleted").rows, matching)
})
