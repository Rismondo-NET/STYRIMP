import assert from "node:assert/strict";
import test from "node:test";
import { escapeExportCsvCell } from "./csv-export.ts";

test("neutralizes spreadsheet formulas in every exported text cell", () => {
  for (const text of ['=HYPERLINK("example")', '+123', '-1+2', '@SUM(1)', ' \t=1', '\r\n+1', '\u0000@NOW()', '\tNorthwind', '\nSN-1001']) {
    const cell = escapeExportCsvCell(text);
    assert.equal(cell, '"\'' + text.replaceAll('"', '""') + '"');
  }
});

test("preserves ordinary identity data and escapes CSV quotes, commas and newlines", () => {
  assert.equal(escapeExportCsvCell('SN-1001'), '"SN-1001"');
  assert.equal(escapeExportCsvCell('Northwind, "Laptop"\nGen 2'), '"Northwind, ""Laptop""\nGen 2"');
  assert.equal(escapeExportCsvCell(''), '""');
});

test("exports all provided matching rows, in their sort order, beyond one page", async () => {
  const { buildAutopilotExportCsv } = await import("./csv-export.ts");
  const rows = Array.from({ length: 36 }, (_, index) => ({ id: String(index), serialNumber: "SN-" + index, manufacturer: index % 4 === 0 ? "Dell" : "Lenovo", model: "Laptop", deviceGroupId: "office", deviceGroupName: "Office", uploadedDate: "2026-09-30T10:42:00Z", productKeyPresent: false, profileId: null, policyId: null }));
  const csv = buildAutopilotExportCsv(rows);
  assert.equal(csv.split("\n").length, 37);
  assert.match(csv.split("\n")[1], /^"SN-0","Dell","Laptop"/);
  assert.match(csv.split("\n")[36], /^"SN-35","Lenovo","Laptop"/);
  const filtered = rows.filter((row) => row.manufacturer === "Dell").reverse();
  const exported = buildAutopilotExportCsv(filtered).split("\n");
  assert.equal(exported.length, 10);
  assert.match(exported[1], /^"SN-32","Dell"/);
  assert.match(exported[9], /^"SN-0","Dell"/);
  assert.ok(exported.every((row) => !row.includes("Lenovo")));
});

test("marks saved copies with the UTC sync time and exports identity presence only", async () => {
  const { buildAutopilotExportCsv } = await import("./csv-export.ts");
  const stale = { serialNumber: "SN-OLD", manufacturer: "Dell", model: "Latitude", productKeyPresent: false, hardwareHashPresent: true, deviceGroupId: "office", deviceGroupName: "Office", uploadedDate: "2026-09-29T10:00:00Z", profileId: null, policyId: null, snapshotSyncedAt: "2026-09-30T02:00:00Z" };
  const lines = buildAutopilotExportCsv([stale, { ...stale, serialNumber: "SN-CURRENT", snapshotSyncedAt: null }]).split("\n");
  assert.match(lines[0], /"Windows Product ID","Hardware hash"/);
  assert.match(lines[0], /"Registration"/);
  assert.match(lines[0], /"Snapshot synced at \(UTC\)"$/);
  assert.match(lines[1], /"Not available","Present","Office","Hash present"/);
  assert.match(lines[1], /"Last synced Partner Center data","2026-09-30T02:00:00Z"$/);
  assert.match(lines[2], /"Partner Center",""$/);
});
