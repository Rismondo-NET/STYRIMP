import assert from "node:assert/strict"
import test from "node:test"
import { estimatePdf, previewOptions } from "./estimate-pdf.ts"

test("the estimate picker searches names and IDs and carries the chosen quantity", () => {
  const match = previewOptions("nimbus", 12).options
  assert.equal(match.length, 1)
  assert.deepEqual(match, previewOptions("FICT-1", 12).options)
  assert.equal(match[0].item.quantity, 12)
  assert.equal(previewOptions("missing", 1).options.length, 0)
})

test("a failed download keeps the selection for retry and sends no prices or labels", async t => {
  const lines = previewOptions("", 3).options
  const draft = structuredClone(lines)
  let calls = 0
  t.mock.method(globalThis, "fetch", async (path, init) => {
    assert.equal(path, "/api/v1/admin/billing/customers/example/estimate-pdf")
    assert.equal(init.method, "POST")
    assert.deepEqual(JSON.parse(init.body), { items: draft.map(line => line.item), validDays: 21, note: "Grüße", currency: "EUR" })
    if (!calls++) return Response.json({ message: "Check the quantity." }, { status: 400 })
    return new Response("%PDF", { headers: { "content-type": "application/pdf" } })
  })
  const download = () => estimatePdf("example", "EUR", lines, 21, "Grüße")
  await assert.rejects(download, /Check the quantity/)
  assert.deepEqual(lines, draft)
  assert.equal(await (await download()).text(), "%PDF")
})

test("an HTML sign-in response is never saved as a PDF", async t => {
  t.mock.method(globalThis, "fetch", async () => new Response("<html></html>"))
  await assert.rejects(estimatePdf("example", "EUR", previewOptions("", 1).options, 14, ""), /could not be downloaded/)
})
