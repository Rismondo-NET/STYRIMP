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
const expired = () => Object.assign(new Error("The device list expired."), { code: "DEVICE_LIST_EXPIRED" });
test("retry keeps the partial list visible but starts a fresh read, even if that read expires", async () => {
    const calls = [];
    let progress;
    const publish = value => { progress = value; };
    await assert.rejects(collectAutopilotDevicePages(async cursor => {
        calls.push(cursor);
        if (!cursor) return { ...page([device("removed")], "a"), totalCount: 3 };
        assert.deepEqual(progress.items.map(item => item.id), ["removed"]);
        throw new Error("Page failed");
    }, { publish }), /Page failed/);
    const result = await collectAutopilotDevicePages(async cursor => {
        calls.push(cursor);
        assert.equal(progress.items[0].id, "removed");
        if (cursor === "b") throw expired();
        return calls.length === 3 ? page([device("also removed")], "b") : page([device("one"), device("two")]);
    });
    assert.deepEqual(calls, [null, "a", null, "b", null]);
    assert.deepEqual(result.items.map(item => item.id), ["one", "two"]);
});
test("expiry mid-load discards removed devices, cursors and warnings before restarting", async () => {
    const calls = [];
    const result = await collectAutopilotDevicePages(async cursor => {
        calls.push(cursor);
        if (calls.length === 1) return { ...page([device("removed"), device("one")], "next"), totalCount: 4,
            message: "Earlier warning", unavailableDeviceGroups: [{ deviceGroupId: "offline" }] };
        if (calls.length === 2) throw expired();
        return { ...(!cursor ? page([device("one"), device("two")], "next") : page([device("three")])), totalCount: 3 };
    });
    assert.deepEqual(calls, [null, "next", null, "next"]);
    assert.deepEqual(result.items.map(item => item.id), ["one", "two", "three"]);
    assert.deepEqual(result.unavailableDeviceGroups, []);
    assert.equal(result.message, null);
});
test("a second expiry is reported instead of restarting indefinitely", async () => {
    const calls = [];
    await assert.rejects(collectAutopilotDevicePages(async cursor => {
        calls.push(cursor);
        if (calls.length > 4) throw new Error("Too many retries");
        if (cursor) throw expired();
        return page([device("one")], "second");
    }), /list expired/);
    assert.deepEqual(calls, [null, "second", null, "second"]);
});
test("counts rows across groups for completeness and unique devices for display", async () => {
    const duplicate = { ...device("one"), deviceGroupId: "other" };
    const read = async cursor => ({
        ...(!cursor ? page([device("one")], "second") : page([duplicate, device("two")])),
        totalCount: 3, deviceGroupCount: 2,
    });
    const result = await collectAutopilotDevicePages(read);
    assert.deepEqual(result.items, [duplicate, device("two")]);
    assert.equal(result.totalCount, 2);
    await assert.rejects(collectAutopilotDevicePages(async cursor => ({ ...await read(cursor), totalCount: 4 })), /devices are missing/);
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
