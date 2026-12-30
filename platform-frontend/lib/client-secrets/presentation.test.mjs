import assert from "node:assert/strict"
import test from "node:test"
import { accessTime, customerAppProblem, expiryStatus, looksLikeSecretId, secretExpiry, secretProblem } from "./presentation.ts"
import { buildClientSecretsFixture, createClientSecretsFixtureRequest } from "../../components/preview/client-secrets-request.ts"

test("customer app validation names one field without echoing credentials", () => {
  const id = "00000000-0000-0000-0000-000000000001"
  const value = "synthetic-private-value"
  assert.match(customerAppProblem("bad", value, null), /client/)
  assert.match(customerAppProblem(id, "", null), /secret value/)
  assert.match(customerAppProblem(id, id, null), /Secret ID/)
  assert.equal(customerAppProblem(id, value, secretExpiry("2027-06-30")), "Enter the expiry date as DD.MM.YYYY.")
  assert.match(customerAppProblem(id, value, secretExpiry("01.01.2000")), /future expiry/)
  assert.equal(customerAppProblem(id, value, secretExpiry("31.12.2099")), null)
})

test("expiry badges handle unknown, expired, soon and future credentials", () => {
  const now = Date.parse("2026-10-01T12:00:00Z")
  assert.deepEqual(expiryStatus({ expiresAt: null }, now), { label: "No expiry recorded", tone: "neutral" })
  assert.deepEqual(expiryStatus({ expiresAt: "invalid" }, now), { label: "No expiry recorded", tone: "neutral" })
  assert.deepEqual(expiryStatus({ expiresAt: new Date(now).toISOString() }, now), { label: "Expired", tone: "destructive" })
  assert.deepEqual(expiryStatus({ expiresAt: new Date(now + 1000).toISOString() }, now), { label: "Expires in 1 day", tone: "pending" })
  assert.deepEqual(expiryStatus({ expiresAt: new Date(now + 31 * 86400000).toISOString() }, now), { label: "Expires in 31 days", tone: "success" })
})

test("the console warns about unreadable, expired and expiring secrets", () => {
  const problems = state => buildClientSecretsFixture(state).credentials.map(secretProblem).filter(Boolean)
  assert.deepEqual(problems(), [])
  assert.deepEqual(problems("unreadable"), ["cannot be read"])
  assert.deepEqual(problems("expired"), ["has expired"])
  assert.deepEqual(problems("expiring"), ["expires within 30 days"])
})

test("secret IDs are detected after whitespace trimming without blocking ordinary secret values", () => {
  for (const value of ["00000000-0000-0000-0000-000000000001", " \nABCDEF01-2345-6789-ABCD-EF0123456789\t ", "{00000000-0000-0000-0000-000000000001}", "00000000000000000000000000000001"]) {
    assert.equal(looksLikeSecretId(value), true)
  }
  for (const value of ["", " \n ", "synthetic-preview-value", "  synthetic~value.with+punc  ", "00000000-0000-0000-0000-000000000001-extra", "prefix-00000000-0000-0000-0000-000000000001", "{00000000-0000-0000-0000-000000000001"]) {
    assert.equal(looksLikeSecretId(value), false)
  }
})

const base = "/api/v1/admin/client-secrets"
const replacement = revision => ({ method: "PUT", body: JSON.stringify({ value: "synthetic-preview-value", expiresAt: new Date(Date.now() + 90 * 86400000).toISOString(), expectedRevision: revision }) })

test("secret preview replaces metadata locally without retaining or returning the value", async () => {
  const initial = buildClientSecretsFixture()
  const request = createClientSecretsFixtureRequest(initial)
  const result = await request(`${base}/AZURE_AD_CLIENT_SECRET`, replacement(initial.revision))
  assert.equal(result.status, 200)
  const status = await result.json()
  assert.equal(status.credentials[0].source, "override")
  assert.equal(status.credentials[0].tenantId, initial.credentials[0].tenantId)
  assert.equal(status.credentials[0].clientId, initial.credentials[0].clientId)
  assert.equal(initial.credentials[0].source, "environment")
  assert.ok(!JSON.stringify(status).includes("synthetic-preview-value"))
  assert.equal((await request("/unknown", { method: "PUT" })).status, 404)
})

test("secret preview exercises conflict reload, disabled replacement and provider validation", async () => {
  const initial = buildClientSecretsFixture()
  const request = createClientSecretsFixtureRequest(initial, "conflict")
  assert.equal((await request(`${base}/AZURE_AD_CLIENT_SECRET`, replacement(initial.revision))).status, 409)
  const latest = await (await request(base)).json()
  assert.equal((await request(`${base}/AZURE_AD_CLIENT_SECRET`, replacement(latest.revision))).status, 200)
  assert.equal((await createClientSecretsFixtureRequest(buildClientSecretsFixture("disabled"))(`${base}/AZURE_AD_CLIENT_SECRET`, replacement(initial.revision))).status, 503)
  assert.equal((await createClientSecretsFixtureRequest(initial, "validation-error")(`${base}/AZURE_AD_CLIENT_SECRET`, replacement(initial.revision))).status, 400)
})

test("expiry uses the last moment of the Vienna day including both clock changes", () => {
  assert.equal(secretExpiry("29.03.2026"), "2026-03-29T21:59:59.999Z")
  assert.equal(secretExpiry("25.10.2026"), "2026-10-25T22:59:59.999Z")
  for (const invalid of ["31.02.2026", "2026-10-25", "", "1/2/2026"]) assert.equal(secretExpiry(invalid), null)
})

test("correcting expiry preserves the saved value change time and the installation switch clears expiry", async () => {
  const initial = buildClientSecretsFixture()
  const send = createClientSecretsFixtureRequest(initial)
  const path = base + "/PARTNER_CENTER_CLIENT_SECRET/"
  const expiresAt = new Date(Date.now() + 10 * 86400000).toISOString()
  const corrected = await (await send(path + "expiry", { method: "POST",
    body: JSON.stringify({ expectedRevision: initial.revision, expiresAt }) })).json()
  assert.equal(corrected.credentials[1].changedAt, initial.credentials[1].changedAt)
  assert.equal(corrected.credentials[1].expiresAt, expiresAt)
  const switched = await (await send(path + "installation", { method: "POST",
    body: JSON.stringify({ expectedRevision: corrected.revision }) })).json()
  assert.equal(switched.credentials[1].source, "environment")
  assert.equal(switched.credentials[1].expiresAt, null)
  assert.equal(switched.credentials[1].expiresSoon, false)
})

test("Entra links accept only full, nonempty application GUIDs and actions use risk order", async () => {
  const { nextStep, entraLink } = await import("./presentation.ts")
  const item = buildClientSecretsFixture().credentials[0]
  assert.ok(entraLink(item.clientId).endsWith("/" + item.clientId))
  for (const id of [null, "", "../", "00000000-0000-0000-0000-000000000000", item.clientId + "?x"])
    assert.equal(entraLink(id), null)
  assert.match(nextStep({ ...item, unreadable: true, expired: true }), /storage/)
  assert.match(nextStep({ ...item, expired: true, configured: false }), /expired/)
  assert.match(nextStep({ ...item, configured: false, expiresSoon: true }), /installation/)
  assert.match(nextStep({ ...item, expiresSoon: true }), /before/)
  assert.match(nextStep(item), /Record/)
  item.expiresAt = "2032-01-01"
  assert.match(nextStep(item), /Check/)
  assert.equal(nextStep({ ...item, checkedAt: "2026-01-01" }), null)
})

test("access before rotation or a Customer Portal app change cannot confirm the new credential", () => {
  const changedAt = "2030-01-02T23:30:00Z"
  for (const app of buildClientSecretsFixture("configured").credentials) {
    const item = { ...app, changedAt }
    assert.equal(accessTime(item, "2030-01-02T23:29:59Z"), "Not seen since the change on 03.01.2030")
    assert.equal(accessTime(item, changedAt), "03.01.2030, 00:30")
    assert.equal(accessTime(item, "2030-01-03T00:30:00Z"), "03.01.2030, 01:30")
    assert.equal(accessTime(item, null), item.key === "AZURE_AD_CLIENT_SECRET" ? "Before this version was installed" : "Not seen yet")
  }
})
