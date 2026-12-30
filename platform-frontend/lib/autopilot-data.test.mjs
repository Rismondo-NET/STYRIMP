import assert from "node:assert/strict";
import test from "node:test";
import { AutopilotDataRequests, collectAutopilotDevicePages } from "./autopilot-data.ts";
const device = (id) => ({ id, deviceGroupId: "example-group" });
const page = (items, nextCursor = null) => ({
    items, nextCursor, hasMore: Boolean(nextCursor), totalCount: items.length, deviceGroupCount: 1, message: null,
});
test("switching customers cancels the old request and ignores its late result", async () => {
    const requests = new AutopilotDataRequests();
    const oldRequest = requests.start("customer-a");
    let completeOld;
    const oldResponse = new Promise((resolve) => { completeOld = resolve; });
    const newRequest = requests.start("customer-b");
    let displayed = "customer-b";
    const finishOld = oldResponse.then((value) => { if (requests.isCurrent(oldRequest))
        displayed = value; });
    completeOld("customer-a");
    await finishOld;
    assert.equal(displayed, "customer-b");
    assert.equal(oldRequest.controller.signal.aborted, true);
    assert.equal(requests.isCurrent(newRequest), true);
});
test("a newer refresh rejects a late failure from the earlier refresh", () => {
    const requests = new AutopilotDataRequests();
    const oldRequest = requests.start("customer-a");
    const newRequest = requests.start("customer-a");
    assert.equal(requests.isCurrent(oldRequest), false);
    assert.equal(requests.isCurrent(newRequest), true);
    requests.cancel();
    assert.equal(requests.isCurrent(newRequest), false);
    assert.equal(newRequest.controller.signal.aborted, true);
});
test("loads every page beyond the former 50-page cutoff", async () => {
    let calls = 0;
    const result = await collectAutopilotDevicePages(async () => {
        calls += 1;
        return page([device(String(calls))], calls < 51 ? String(calls) : null);
    });
    assert.equal(calls, 51);
    assert.equal(result.items.length, 51);
});
test("deduplicates devices repeated across pages", async () => {
    let calls = 0;
    const result = await collectAutopilotDevicePages(async () => ++calls === 1 ? page([device("one")], "next") : page([device("one"), device("two")]));
    assert.deepEqual(result.items.map((item) => item.id), ["one", "two"]);
});
test("rejects a repeated cursor instead of showing an incomplete device list", async () => {
    await assert.rejects(() => collectAutopilotDevicePages(async () => page([device("one")], "same")), /could not finish loading/);
});
test("rejects a missing cursor when more devices remain", async () => {
    await assert.rejects(() => collectAutopilotDevicePages(async () => ({ ...page([device("one")]), hasMore: true })), /could not finish loading/);
});
test("keeps unavailable group warnings from every page", async () => {
    let calls = 0;
    const result = await collectAutopilotDevicePages(async () => {
        calls += 1;
        return {
            ...page([device(String(calls))], calls === 1 ? "next" : null),
            message: "Some devices are from the last sync.",
            unavailableDeviceGroups: [{ deviceGroupId: String(calls), deviceGroupName: String(calls), snapshotDeviceCount: 1, snapshotSyncedAt: null }],
        };
    });
    assert.deepEqual(result.unavailableDeviceGroups.map((group) => group.deviceGroupId), ["1", "2"]);
});
test("publishes loaded devices before reading the next page and resumes a failed cursor", async () => {
    let progress;
    const calls = [];
    const publish = value => { progress = value; };
    await assert.rejects(collectAutopilotDevicePages(async cursor => {
        calls.push(cursor);
        if (!cursor) return { ...page([device("one")], "a"), totalCount: 3, message: "Earlier warning",
            unavailableDeviceGroups: [{ deviceGroupId: "offline" }] };
        assert.deepEqual(progress.items.map(item => item.id), cursor === "a" ? ["one"] : ["one", "two"]);
        assert.equal(progress.totalCount, 3);
        if (cursor === "a") return { ...page([device("one"), device("two")], "b"), totalCount: 3 };
        throw new Error("Page failed");
    }, { publish }), /Page failed/);
    const result = await collectAutopilotDevicePages(async cursor => {
        calls.push(cursor);
        return { ...page([device("three")]), totalCount: 3 };
    }, { resume: progress, publish });
    assert.deepEqual(calls, [null, "a", "b", "b"]);
    assert.deepEqual(result.items.map(item => item.id), ["one", "two", "three"]);
    assert.deepEqual(result.unavailableDeviceGroups, [{ deviceGroupId: "offline" }]);
    assert.equal(result.message, "Earlier warning");
    assert.equal(progress.items.length, 2, "previous snapshots stay unchanged");
});
test("a late page after a customer switch cannot publish rows or start another read", async () => {
    const requests = new AutopilotDataRequests();
    const previous = requests.start("customer-a");
    const visible = [];
    const calls = [];
    await assert.rejects(collectAutopilotDevicePages(async cursor => {
        calls.push(cursor);
        if (!cursor) return page([device("first")], "a");
        requests.start("customer-b");
        return page([device("late")], "b");
    }, { signal: previous.controller.signal, publish: list => visible.push(list.items.length) }), { name: "AbortError" });
    assert.deepEqual(visible, [1]);
    assert.deepEqual(calls, [null, "a"]);
});
test("a short final page cannot release an incomplete inventory for export", async () => {
    await assert.rejects(collectAutopilotDevicePages(async cursor => ({
        ...page([device(cursor ? "two" : "one")], cursor ? null : "next"), totalCount: 3,
    })), /devices are missing/);
});
