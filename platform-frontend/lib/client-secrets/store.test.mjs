import assert from "node:assert/strict"
import { createCipheriv, randomBytes, randomUUID } from "node:crypto"
import { mkdtemp, readFile, rename, rm, writeFile } from "node:fs/promises"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import { BOOTSTRAP_REVISION, readCustomerApp, readCurrentClientSecret } from "./store.mjs"

const NAME = "AZURE_AD_CLIENT_SECRET"
const SYNTHETIC_SECRET = "synthetic-secret-for-tests"

async function fixture(t) {
  const root = await mkdtemp(join(tmpdir(), "styrimp-client-secrets-test-"))
  t.after(() => rm(root, { recursive: true, force: true }))
  const key = randomBytes(32)
  const env = { CLIENT_SECRETS_ROOT: root, CLIENT_SECRETS_ENCRYPTION_KEY: key.toString("base64"), [NAME]: "synthetic-bootstrap", PARTNER_CENTER_CLIENT_SECRET: "synthetic-partner-bootstrap" }
  return { root, key, env }
}

function payload(value = SYNTHETIC_SECRET) {
  return { revision: randomUUID(), updatedAt: "2026-09-30T01:00:00.0000000+00:00", credentials: { [NAME]: { value, expiresAt: "2027-09-30T01:00:00+00:00", changedAt: "2026-09-30T01:00:00Z" } } }
}

function envelope(data, key, aad = "skye-client-secrets:v1") {
  const nonce = randomBytes(12)
  const cipher = createCipheriv("aes-256-gcm", key, nonce)
  cipher.setAAD(Buffer.from(aad))
  const ciphertext = Buffer.concat([cipher.update(JSON.stringify(data), "utf8"), cipher.final()])
  return { version: 1, nonce: nonce.toString("base64"), ciphertext: ciphertext.toString("base64"), tag: cipher.getAuthTag().toString("base64") }
}

async function publish(root, data, key) {
  const next = join(root, "next.json")
  await writeFile(next, JSON.stringify(envelope(data, key)))
  await rename(next, join(root, "client-secrets.json"))
}

const cases = new URL("../../../tests/Platform.Tests/customer-credential-cases.json", import.meta.url)
for (const item of JSON.parse(await readFile(cases, "utf8"))) {
  test("shared customer credential · " + item.name, async t => {
    const { env, key, root } = await fixture(t)
    env.AZURE_AD_CLIENT_ID = "00000000-0000-0000-0000-000000000001"
    env.PARTNER_CENTER_CLIENT_ID = "00000000-0000-0000-0000-000000000002"
    env.CUSTOMER_PORTAL_CLIENT_ID = item.id
    env.CUSTOMER_PORTAL_CLIENT_SECRET = item.secret
    const now = new Date().toISOString()
    if (item.saved) {
      const credentials = { CUSTOMER_PORTAL_CLIENT_SECRET: { ...item.saved, changedAt: now, expiresAt: now } }
      const file = envelope({ revision: randomUUID(), updatedAt: now, credentials }, key, "styrimp-customer-app:v1")
      await writeFile(join(root, "customer-app.json"), JSON.stringify(file))
    }
    if (item.preparedPartnerId) {
      const prepared = { clientId: item.preparedPartnerId, value: "synthetic-partner", expiresAt: now }
      const apps = { PARTNER_CENTER_CLIENT_SECRET: { prepared, preparedAt: now, generation: BOOTSTRAP_REVISION } }
      const file = envelope({ revision: randomUUID(), apps }, key, "styrimp-app-replacements:v1")
      await writeFile(join(root, "app-replacements.json"), JSON.stringify(file))
    }
    if (item.expected === "unreadable") return assert.rejects(readCustomerApp(env), /storage could not be read/)
    const result = await readCustomerApp(env)
    assert.equal(result.clientId ?? "disabled", item.expected)
    assert.equal(result.clientSecret, item.value)
  })
}

test("environment bootstrap is used only while no override exists", async (t) => {
  const { env } = await fixture(t)
  assert.deepEqual(await readCurrentClientSecret(NAME, env), { value: env[NAME], revision: BOOTSTRAP_REVISION })
  assert.deepEqual(await readCurrentClientSecret(NAME, { [NAME]: "synthetic-bootstrap" }), { value: "synthetic-bootstrap", revision: BOOTSTRAP_REVISION })
})

test("each read observes atomically replaced revisions, independent secrets and clear", async (t) => {
  const { root, key, env } = await fixture(t)
  const first = payload()
  first.installationDates = { [NAME]: { expiresAt: "2030-01-01T22:59:59Z" } }
  await publish(root, first, key)
  assert.deepEqual(await readCurrentClientSecret(NAME, env), { value: SYNTHETIC_SECRET, revision: first.revision })
  assert.deepEqual(await readCurrentClientSecret("PARTNER_CENTER_CLIENT_SECRET", env), { value: env.PARTNER_CENTER_CLIENT_SECRET, revision: first.revision })
  const second = payload("synthetic-new-revision")
  await publish(root, second, key)
  assert.deepEqual(await readCurrentClientSecret(NAME, env), { value: "synthetic-new-revision", revision: second.revision })
  const cleared = { revision: randomUUID(), updatedAt: "2026-09-30T01:00:00Z", credentials: {} }
  await publish(root, cleared, key)
  assert.deepEqual(await readCurrentClientSecret(NAME, env), { value: env[NAME], revision: cleared.revision })
})

test("ciphertext tampering and wrong authentication data fail closed", async (t) => {
  const { root, key, env } = await fixture(t)
  const sealed = envelope(payload(), key)
  const corrupted = Buffer.from(sealed.ciphertext, "base64")
  corrupted[0] ^= 1
  await writeFile(join(root, "client-secrets.json"), JSON.stringify({ ...sealed, ciphertext: corrupted.toString("base64") }))
  await assert.rejects(readCurrentClientSecret(NAME, env), /storage could not be read/)
  await writeFile(join(root, "client-secrets.json"), JSON.stringify(envelope(payload(), key, "other-product")))
  await assert.rejects(readCurrentClientSecret(NAME, env), /storage could not be read/)
})

test("wrong keys and invalid key configuration never fall back silently", async (t) => {
  const { root, key, env } = await fixture(t)
  await publish(root, payload(), key)
  for (const changed of [{ CLIENT_SECRETS_ENCRYPTION_KEY: randomBytes(32).toString("base64") }, { CLIENT_SECRETS_ENCRYPTION_KEY: "invalid" }, { CLIENT_SECRETS_ROOT: undefined }, { CLIENT_SECRETS_ROOT: "relative/store" }]) {
    await assert.rejects(readCurrentClientSecret(NAME, { ...env, ...changed }), /storage could not be read/)
  }
})

test("invalid encrypted schema, expiry, and oversized files fail closed", async (t) => {
  const { root, key, env } = await fixture(t)
  const invalidExpiry = payload()
  invalidExpiry.credentials[NAME].expiresAt = "not-a-date"
  const unknownKey = payload()
  unknownKey.credentials.UNRELATED_SECRET = unknownKey.credentials[NAME]
  for (const data of [invalidExpiry, unknownKey, payload("   "), { ...payload(), revision: BOOTSTRAP_REVISION }, { ...payload(), revision: null }]) {
    await publish(root, data, key)
    await assert.rejects(readCurrentClientSecret(NAME, env), /storage could not be read/)
  }
  await writeFile(join(root, "client-secrets.json"), "x".repeat(1024 * 1024 + 1))
  await assert.rejects(readCurrentClientSecret(NAME, env), /storage could not be read/)
})

test("storage errors expose no encrypted or secret values", async (t) => {
  const { root, env } = await fixture(t)
  await writeFile(join(root, "client-secrets.json"), `invalid-json-${SYNTHETIC_SECRET}`)
  await assert.rejects(readCurrentClientSecret(NAME, env), (error) => !error.message.includes(SYNTHETIC_SECRET) && /storage could not be read/.test(error.message))
})

// Synthetic fixture produced by the .NET runtime store, including DateTimeOffset UTC encoding.
test(".NET-generated AES-GCM envelope is compatible with the Node reader", async (t) => {
  const { root, env } = await fixture(t)
  const sealed = {"version": 1, "nonce": "kxl2xF0VKvJg9A19", "ciphertext": "zwMTCSjxm0F//gdlws3JIf0Vmu0/WOl5Q0GWQrpOa3j24hMDKuUwNGRhAj5q7Dt5R70XMX+D0/qf5oCBohG/oOlwjMVf6ydnWZaj2MjtAoS7OBydFLKtQb0L70mI8Jt/3aQG+xerJiTjR2F9e+4IkUGVG+Af1xZ/4Ga47swP18Qz9DuMd920P+aMl4nsuXHdF48/UyZqxvO5xZkGE0kPf7x2a+FfPqSTcOxYZf1S0uqRGvFSFYIoCHKc5B30OXlVtX5xIf/KyDVnDFRI6MNY2U6dY/E9IS8O7Iq9PU+Uexypij8QEg6SLFXPM4njRRHyn09/syIjGejT2pBMBJCsq0OqlCtf9R1rYoIoSWv16pc=", "tag": "mo8EuTVHPk7bs9+4+/RhaQ=="}
  await writeFile(join(root, "client-secrets.json"), JSON.stringify(sealed))
  const current = await readCurrentClientSecret(NAME, { ...env, CLIENT_SECRETS_ENCRYPTION_KEY: "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=" }) // gitleaks:allow, invented value
  assert.deepEqual(current, { value: "dotnet-synthetic-secret", revision: "00000000-0000-0000-0000-000000000003" })
})

test("the .NET customer snapshot takes precedence as a pair and cannot be exchanged with the staff file", async t => {
  const { root, env } = await fixture(t)
  env.CLIENT_SECRETS_ENCRYPTION_KEY = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=" // gitleaks:allow, invented value
  env.CUSTOMER_PORTAL_CLIENT_ID = randomUUID()
  env.CUSTOMER_PORTAL_CLIENT_SECRET = "bootstrap"
  assert.equal((await readCustomerApp(env)).clientId, env.CUSTOMER_PORTAL_CLIENT_ID)
  const sealed = {"version":1,"nonce":"6d5Z7DuMlgAgSEsM","ciphertext":"SVFhSMgJl2HQ9kKr4quRw9XLQUUKQiVFyFLIaPflaMLE8Jjwhoa7U8cen1xrliuvsSjc5yB4eQlLRjAakCpxPzvagwKVBiF4\u002BuQECr/u4ukRdht3O13wQEKm5D1bgBo3xGcoZojJR\u002Bfce9xwB27fS1\u002BenBXzfq1uWcwK8R3Ud06nZVTSN1PTJqOZ3PlGCEWyfaD3O2e\u002B3Ncolso19FupoMOvkuSFJiZHITI4fE\u002BgUescDoSp26ntnlN5c0FRoAGCAjV5xtybY1WFRS7RyETBIumiPDDj8/aV4jRLZFmcgv9Q6UacSaZTJwdsH\u002BKxcKBNzCEgFZOq1jpeUMspm3tfMH0roLO6L5p5hyXrvhfRn8g\u002BSK/NejbG6JM9\u002BsirZ0xx6uQ6btRDkmlUhJPE5LQgPpG8g2SnN6bwHgG7kmqBYW5S","tag":"WNLGHxdeuHLYBnT1BHTUOw=="}
  const path = join(root, "customer-app.json")
  await writeFile(path, JSON.stringify(sealed))
  assert.deepEqual(await readCustomerApp(env), { clientId: "00000000-0000-0000-0000-000000000005", clientSecret: "dotnet-customer" })
  await assert.rejects(readCustomerApp({ ...env, CLIENT_SECRETS_ENCRYPTION_KEY: randomBytes(32).toString("base64") }))
  await writeFile(join(root, "client-secrets.json"), JSON.stringify(sealed))
  await assert.rejects(readCurrentClientSecret(NAME, env))
  assert.equal((await readCustomerApp(env)).clientSecret, "dotnet-customer")
  const key = Buffer.from(env.CLIENT_SECRETS_ENCRYPTION_KEY, "base64")
  await writeFile(path, JSON.stringify(envelope(payload(), key)))
  await assert.rejects(readCustomerApp(env))
  await publish(root, payload(), key)
  assert.equal((await readCurrentClientSecret(NAME, env)).value, SYNTHETIC_SECRET)
})

test("the replacement overlay changes complete pairs and session generations while legacy files stay usable", async t => {
  const { root, env, key } = await fixture(t)
  const portal = "CUSTOMER_PORTAL_CLIENT_SECRET"
  const partner = "PARTNER_CENTER_CLIENT_SECRET"
  const file = join(root, "app-replacements.json")
  const aad = "styrimp-app-replacements:v1"
  const now = new Date().toISOString()
  const original = { clientId: randomUUID(), value: "synthetic-original", changedAt: now, expiresAt: now }
  const customer = { clientId: randomUUID(), value: "synthetic-customer", expiresAt: now }
  const integration = { clientId: randomUUID(), value: "synthetic-integration", expiresAt: now }
  const legacy = { ...payload(), credentials: { [portal]: original } }
  await writeFile(join(root, "customer-app.json"), JSON.stringify(envelope(legacy, key, "styrimp-customer-app:v1")))
  const save = async apps => writeFile(file, JSON.stringify(envelope({ revision: randomUUID(), apps }, key, aad)))
  await save({ [portal]: { prepared: customer, preparedAt: now, generation: BOOTSTRAP_REVISION } })
  assert.deepEqual(await readCustomerApp(env), { clientId: original.clientId, clientSecret: original.value })
  const generation = randomUUID()
  const apps = {
    [portal]: { current: customer, previous: original, activatedAt: now, generation },
    [partner]: { current: integration, activatedAt: now, generation: randomUUID() },
  }
  await save(apps)
  assert.deepEqual(await readCustomerApp(env), { clientId: customer.clientId, clientSecret: customer.value, generation })
  assert.deepEqual(await readCurrentClientSecret(partner, env), { clientId: integration.clientId, value: integration.value, revision: apps[partner].generation })
  const restored = randomUUID()
  await save({ [portal]: { activatedAt: now, generation: restored } })
  assert.deepEqual(await readCustomerApp(env), { clientId: original.clientId, clientSecret: original.value, generation: restored })
  for (const invalid of [{ [portal]: { current: customer } }, { ...apps, [partner]: apps[portal] }, { [portal]: { current: {}, generation, activatedAt: now } }]) {
    await save(invalid)
    await assert.rejects(readCustomerApp(env), /storage could not be read/)
  }
  await writeFile(file, "corrupt")
  await assert.rejects(readCustomerApp(env), /storage could not be read/)
  await assert.rejects(readCurrentClientSecret(partner, env), /storage could not be read/)
  assert.equal((await readCurrentClientSecret(NAME, env)).value, env[NAME])
})

test("MSP activation is independent of the customer and partner store, damaged MSP never falls back", async t => {
  const { root, key, env } = await fixture(t)
  const { readMspApp } = await import("./store.mjs")
  env.AZURE_AD_CLIENT_ID = randomUUID()
  const generation = randomUUID()
  const clientId = randomUUID()
  const active = { generation, activatedAt: "2030-01-01T00:00:00Z", current: { clientId, value: SYNTHETIC_SECRET } }
  const file = join(root, "msp-app.json")
  const write = data => writeFile(file, JSON.stringify(envelope({ revision: randomUUID(), apps: { [NAME]: data } }, key, "styrimp-msp-app:v1")))
  assert.equal((await readMspApp(env)).generation, undefined)
  await write(active)
  const resolved = await readMspApp(env)
  assert.equal(resolved.clientId, clientId)
  assert.equal(resolved.generation, generation)
  assert.equal(resolved.clientSecret, SYNTHETIC_SECRET)
  await write({ ...active, generation: BOOTSTRAP_REVISION })
  await assert.rejects(readMspApp(env))
  await writeFile(file, "broken")
  await assert.rejects(readMspApp(env))
  assert.equal((await readCurrentClientSecret("PARTNER_CENTER_CLIENT_SECRET", env)).value, env.PARTNER_CENTER_CLIENT_SECRET)
  assert.equal((await readCustomerApp(env)).clientId, undefined)
})

test("staff readers wait for a published return after the deadline and leave customers signed in", async t => {
  const { root, key, env } = await fixture(t)
  const { readMspApp, MspRollbackPendingError } = await import("./store.mjs")
  env.AZURE_AD_CLIENT_ID = randomUUID()
  env.CUSTOMER_PORTAL_CLIENT_ID = randomUUID()
  env.CUSTOMER_PORTAL_CLIENT_SECRET = "synthetic-customer"
  const customer = await readCustomerApp(env)
  const current = { clientId: randomUUID(), value: SYNTHETIC_SECRET }
  const previous = { clientId: env.AZURE_AD_CLIENT_ID, value: env[NAME] }
  const activatedAt = "2024-01-01T00:00:00Z"
  const confirmBy = "2024-01-01T00:30:00Z"
  const generation = randomUUID()
  const write = data => writeFile(join(root, "msp-app.json"),
    JSON.stringify(envelope({ revision: randomUUID(), apps: { [NAME]: data } }, key, "styrimp-msp-app:v1")))
  await write({ activatedAt, generation, current, previous, confirmBy })
  let now = Date.parse(confirmBy)
  const read = () => readMspApp(env, () => now)
  assert.equal((await read()).clientId, current.clientId)
  now++
  await assert.rejects(read(), MspRollbackPendingError)
  await assert.rejects(readCurrentClientSecret(NAME, env), MspRollbackPendingError)
  assert.deepEqual(await readCustomerApp(env), customer)
  await write({ activatedAt, generation: randomUUID(), current: previous })
  assert.equal((await read()).clientId, previous.clientId)
  await write({ activatedAt, generation, current, previous })
  assert.equal((await read()).clientId, current.clientId)
})
