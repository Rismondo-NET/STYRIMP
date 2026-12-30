import { createDecipheriv } from "node:crypto"
import { open } from "node:fs/promises"
import { isAbsolute, join } from "node:path"

export const BOOTSTRAP_REVISION = "00000000-0000-0000-0000-000000000000"
export const CLIENT_SECRET_KEYS = ["AZURE_AD_CLIENT_SECRET", "PARTNER_CENTER_CLIENT_SECRET"]
const MAX_STORE_BYTES = 1024 * 1024
const STORE_AAD = Buffer.from("skye-client-secrets:v1", "utf8")
const STORAGE_ERROR = "Client secret storage could not be read. Use the recovery script or ask the platform administrator to check its configuration."

function isRecord(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value)
}

function decodeBase64(value, bytes) {
  if (typeof value !== "string" || !/^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$/.test(value)) {
    throw new Error(STORAGE_ERROR)
  }
  const decoded = Buffer.from(value, "base64")
  if (decoded.toString("base64") !== value || (bytes !== undefined && decoded.length !== bytes)) {
    throw new Error(STORAGE_ERROR)
  }
  return decoded
}

function validTimestamp(value) {
  return typeof value === "string" && /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|\+00:00)$/.test(value) && Number.isFinite(Date.parse(value))
}

function decryptStore(raw, key, customer, environment) {
  const envelope = JSON.parse(raw)
  if (!isRecord(envelope) || envelope.version !== 1) throw new Error(STORAGE_ERROR)
  const decipher = createDecipheriv("aes-256-gcm", key, decodeBase64(envelope.nonce, 12))
  decipher.setAAD(customer === "apps" ? Buffer.from("styrimp-app-replacements:v1") : customer ? Buffer.from("styrimp-customer-app:v1") : STORE_AAD)
  decipher.setAuthTag(decodeBase64(envelope.tag, 16))
  const payload = JSON.parse(Buffer.concat([decipher.update(decodeBase64(envelope.ciphertext)), decipher.final()]).toString("utf8"))
  if (customer === "apps") return validateApps(payload, environment)
  if (!isRecord(payload) || typeof payload.revision !== "string" || payload.revision === BOOTSTRAP_REVISION || !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(payload.revision) || !validTimestamp(payload.updatedAt) || !isRecord(payload.credentials)) {
    throw new Error(STORAGE_ERROR)
  }
  for (const [name, credential] of Object.entries(payload.credentials)) {
    if ((customer ? name !== "CUSTOMER_PORTAL_CLIENT_SECRET" : !CLIENT_SECRET_KEYS.includes(name)) || !isRecord(credential) || typeof credential.value !== "string" || credential.value.trim().length === 0 || credential.value.length > 8192 || !validTimestamp(credential.expiresAt) || !validTimestamp(credential.changedAt)) {
      throw new Error(STORAGE_ERROR)
    }
  }
  return payload
}

const customerKey = "CUSTOMER_PORTAL_CLIENT_SECRET"
const partnerKey = "PARTNER_CENTER_CLIENT_SECRET"
const guid = value => typeof value === "string" && value !== BOOTSTRAP_REVISION &&
  /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value)

function installationCustomerId(env) {
  const id = env.CUSTOMER_PORTAL_CLIENT_ID?.trim().toLowerCase()
  if (!guid(id) || !env[customerKey]?.trim() ||
      [env.AZURE_AD_CLIENT_ID, env.PARTNER_CENTER_CLIENT_ID].some(other => other?.trim().toLowerCase() === id)) return undefined
  return id
}

function validateApps(snapshot, env) {
  if (!isRecord(snapshot) || !guid(snapshot.revision) || !isRecord(snapshot.apps)) throw new Error(STORAGE_ERROR)
  const ids = new Set([env.AZURE_AD_CLIENT_ID?.trim().toLowerCase()])
  for (const [name, app] of Object.entries(snapshot.apps)) {
    if (![partnerKey, customerKey].includes(name) || !isRecord(app) ||
        (app.prepared != null) !== (app.preparedAt != null) || (app.prepared && !app.prepared.expiresAt) ||
        (app.previous && (!app.current || app.prepared)) || (app.current && !app.activatedAt) ||
        (app.preparedAt != null && !validTimestamp(app.preparedAt)) ||
        (app.activatedAt != null ? !validTimestamp(app.activatedAt) || !guid(app.generation) : app.generation !== BOOTSTRAP_REVISION))
      throw new Error(STORAGE_ERROR)
    const other = name === customerKey ? env.PARTNER_CENTER_CLIENT_ID : installationCustomerId(env)
    for (const pair of [app.current, app.prepared, app.previous]) {
      if (pair == null) continue
      if (!isRecord(pair) || !guid(pair.clientId) || ids.has(pair.clientId.toLowerCase()) ||
          other?.trim().toLowerCase() === pair.clientId.toLowerCase() || typeof pair.value !== "string" ||
          !pair.value.trim() || pair.value.length > 8192 || (pair.expiresAt != null && !validTimestamp(pair.expiresAt)))
        throw new Error(STORAGE_ERROR)
      ids.add(pair.clientId.toLowerCase())
    }
  }
  return snapshot
}

// Resolve both fields from one snapshot. The fixed staff app stays available for recovery.
async function resolve(name, env) {
  const snapshot = name === CLIENT_SECRET_KEYS[0] ? null : await readStore(env, "apps")
  const entry = snapshot?.apps[name]
  const generation = entry?.activatedAt ? entry.generation : undefined
  const customer = name === customerKey
  const original = entry?.current ? null : await readStore(env, customer)
  const saved = entry?.current ?? original?.credentials[name]
  if (customer && saved && !guid(saved.clientId)) throw new Error(STORAGE_ERROR)
  const clientId = customer ? (saved ? saved.clientId.toLowerCase() : installationCustomerId(env))
    : entry?.current?.clientId ?? (name === partnerKey ? env.PARTNER_CENTER_CLIENT_ID : env.AZURE_AD_CLIENT_ID)
  if (customer && clientId && [env.AZURE_AD_CLIENT_ID, env.PARTNER_CENTER_CLIENT_ID,
    ...["current", "prepared", "previous"].map(field => snapshot?.apps[partnerKey]?.[field]?.clientId)]
    .some(id => id && id.trim().toLowerCase() === clientId.trim().toLowerCase())) throw new Error(STORAGE_ERROR)
  return { clientId, value: saved?.value ?? (customer ? clientId && env[name].trim() : env[name]), generation,
    revision: entry?.current ? generation : original?.revision ?? BOOTSTRAP_REVISION }
}

export async function readCurrentClientSecret(name, environment = process.env) {
  if (!CLIENT_SECRET_KEYS.includes(name)) throw new Error("This client secret cannot be changed.")
  const { value, revision, clientId } = await resolve(name, environment)
  if (!value) throw new Error("The client secret is not configured. Use the recovery script or ask the platform administrator to configure it.")
  return { value, revision, ...(clientId ? { clientId } : {}) }
}

export async function readCustomerApp(environment = process.env) {
  const { clientId, value, generation } = await resolve(customerKey, environment)
  return { clientId, clientSecret: value, ...(generation ? { generation } : {}) }
}

async function readStore(environment, customer) {
  const root = environment.CLIENT_SECRETS_ROOT
  const encodedKey = environment.CLIENT_SECRETS_ENCRYPTION_KEY
  let payload = null
  if (root || encodedKey) {
    if (!root || !encodedKey || !isAbsolute(root)) throw new Error(STORAGE_ERROR)
    let file
    try {
      const key = decodeBase64(encodedKey, 32)
      try {
        file = await open(join(root, customer === "apps" ? "app-replacements.json" : customer ? "customer-app.json" : "client-secrets.json"), "r")
      } catch (error) {
        if (error?.code !== "ENOENT") throw error
      }
      if (file) {
        if ((await file.stat()).size > MAX_STORE_BYTES) throw new Error(STORAGE_ERROR)
        const raw = await file.readFile({ encoding: "utf8" })
        if (Buffer.byteLength(raw) > MAX_STORE_BYTES) throw new Error(STORAGE_ERROR)
        payload = decryptStore(raw, key, customer, environment)
      }
    } catch {
      throw new Error(STORAGE_ERROR)
    } finally {
      await file?.close()
    }
  }
  return payload
}
