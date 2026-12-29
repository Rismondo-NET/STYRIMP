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

function decryptStore(raw, key, customer) {
  const envelope = JSON.parse(raw)
  if (!isRecord(envelope) || envelope.version !== 1) throw new Error(STORAGE_ERROR)
  const decipher = createDecipheriv("aes-256-gcm", key, decodeBase64(envelope.nonce, 12))
  decipher.setAAD(customer ? Buffer.from("styrimp-customer-app:v1") : STORE_AAD)
  decipher.setAuthTag(decodeBase64(envelope.tag, 16))
  const payload = JSON.parse(Buffer.concat([decipher.update(decodeBase64(envelope.ciphertext)), decipher.final()]).toString("utf8"))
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

// Node file and crypto imports keep this reader out of browser bundles.
// No cache: sign-in, callback, and refresh observe each atomic publication.
export async function readCurrentClientSecret(name, environment = process.env) {
  if (!CLIENT_SECRET_KEYS.includes(name)) throw new Error("This client secret cannot be changed.")
  const payload = await readStore(environment, false)
  const value = payload?.credentials[name]?.value ?? environment[name]
  if (!value) throw new Error("The client secret is not configured. Use the recovery script or ask the platform administrator to configure it.")
  return { value, revision: payload?.revision ?? BOOTSTRAP_REVISION }
}

export async function readCustomerApp(environment = process.env) {
  const payload = await readStore(environment, true)
  const saved = payload?.credentials.CUSTOMER_PORTAL_CLIENT_SECRET
  if (saved) {
    if (typeof saved.clientId !== "string" || !saved.clientId) throw new Error(STORAGE_ERROR)
    return { clientId: saved.clientId, clientSecret: saved.value }
  }
  return { clientId: environment.CUSTOMER_PORTAL_CLIENT_ID, clientSecret: environment.CUSTOMER_PORTAL_CLIENT_SECRET?.trim() }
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
        file = await open(join(root, customer ? "customer-app.json" : "client-secrets.json"), "r")
      } catch (error) {
        if (error?.code !== "ENOENT") throw error
      }
      if (file) {
        if ((await file.stat()).size > MAX_STORE_BYTES) throw new Error(STORAGE_ERROR)
        const raw = await file.readFile({ encoding: "utf8" })
        if (Buffer.byteLength(raw) > MAX_STORE_BYTES) throw new Error(STORAGE_ERROR)
        payload = decryptStore(raw, key, customer)
      }
    } catch {
      throw new Error(STORAGE_ERROR)
    } finally {
      await file?.close()
    }
  }
  return payload
}
