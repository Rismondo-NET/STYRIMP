import assert from "node:assert/strict"
import { createCipheriv, randomBytes, randomUUID } from "node:crypto"
import { mkdtemp, rename, rm, writeFile } from "node:fs/promises"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import { BOOTSTRAP_REVISION, readCurrentClientSecret } from "./store.mjs"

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

test("environment bootstrap is used only while no override exists", async (t) => {
  const { env } = await fixture(t)
  assert.deepEqual(await readCurrentClientSecret(NAME, env), { value: env[NAME], revision: BOOTSTRAP_REVISION })
  assert.deepEqual(await readCurrentClientSecret(NAME, { [NAME]: "synthetic-bootstrap" }), { value: "synthetic-bootstrap", revision: BOOTSTRAP_REVISION })
})

test("each read observes atomically replaced revisions, independent secrets and clear", async (t) => {
  const { root, key, env } = await fixture(t)
  const first = payload()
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
