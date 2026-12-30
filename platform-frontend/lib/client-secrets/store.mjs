import { createDecipheriv, createHmac } from "node:crypto"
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
  decipher.setAAD(customer === "msp" ? Buffer.from("styrimp-msp-app:v1") : customer === "apps" ? Buffer.from("styrimp-app-replacements:v1") : customer ? Buffer.from("styrimp-customer-app:v1") : STORE_AAD)
  decipher.setAuthTag(decodeBase64(envelope.tag, 16))
  const payload = JSON.parse(Buffer.concat([decipher.update(decodeBase64(envelope.ciphertext)), decipher.final()]).toString("utf8"))
  if (customer === "apps" || customer === "msp") return validateApps(payload, environment, customer === "msp")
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

function validateApps(snapshot, env, msp) {
  if (!isRecord(snapshot) || !guid(snapshot.revision) || !isRecord(snapshot.apps)) throw new Error(STORAGE_ERROR)
  if (msp && Object.keys(snapshot.apps).length !== 1) throw new Error(STORAGE_ERROR)
  const ids = new Set([(msp ? env.PARTNER_CENTER_CLIENT_ID : env.AZURE_AD_CLIENT_ID)?.trim().toLowerCase()])
  for (const [name, app] of Object.entries(snapshot.apps)) {
    if ((msp ? name !== CLIENT_SECRET_KEYS[0] : ![partnerKey, customerKey].includes(name)) || !isRecord(app) ||
        (app.confirmBy != null && (!msp || !app.previous || !validTimestamp(app.confirmBy) ||
          Date.parse(app.confirmBy) !== Date.parse(app.activatedAt) + 1800000 || app.trial || app.proof)) ||
        (app.trial && app.proof) ||
        (app.prepared != null) !== (app.preparedAt != null) || (app.prepared && !app.prepared.expiresAt) ||
        (app.previous && (!app.current || app.prepared)) || (app.current && !app.activatedAt) ||
        (app.preparedAt != null && !validTimestamp(app.preparedAt)) ||
        (app.activatedAt != null ? !validTimestamp(app.activatedAt) || !guid(app.generation) : app.generation !== BOOTSTRAP_REVISION))
      throw new Error(STORAGE_ERROR)
    const trial = app.trial ?? app.proof
    if (trial != null && (!msp || !guid(trial.actor) || !validTimestamp(trial.at) ||
      trial.target !== (app.prepared ? "prepared" : app.previous ? "previous" : null) ||
      !decodeBase64(trial.binding, 32) || (app.trial ? !decodeBase64(trial.ticketHash, 32) : trial.ticketHash != null)))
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

export class MspRollbackPendingError extends Error {}

export function mspRollbackPending(app, now = Date.now()) {
  return app?.confirmBy != null && now > Date.parse(app.confirmBy)
}

// Resolve both fields from one snapshot. Each sign-in app has an independent file.
async function resolve(name, env, clock = Date.now) {
  const snapshot = await readStore(env, name === CLIENT_SECRET_KEYS[0] ? "msp" : "apps")
  const entry = snapshot?.apps[name]
  // The API alone publishes the return. Never select a different pair in the web reader.
  if (name === CLIENT_SECRET_KEYS[0] && mspRollbackPending(entry, clock())) throw new MspRollbackPendingError()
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
  return { clientId, entry, value: saved?.value ?? (customer ? clientId && env[name].trim() : env[name]), generation,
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
        file = await open(join(root, customer === "msp" ? "msp-app.json" : customer === "apps" ? "app-replacements.json" : customer ? "customer-app.json" : "client-secrets.json"), "r")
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

export async function readMspApp(environment = process.env, clock = Date.now) {
  const { clientId, value, generation, entry } = await resolve(CLIENT_SECRET_KEYS[0], environment, clock)
  if (!clientId || !value) throw new Error(STORAGE_ERROR)
  return { clientId, clientSecret: value, generation, activatedAt: entry?.activatedAt, confirmBy: entry?.confirmBy }
}

export function staffSessionKey(app, environment = process.env) {
  const root = environment.AUTH_SECRET || environment.NEXTAUTH_SECRET
  if (!root) throw new Error(STORAGE_ERROR)
  return app.generation ? createHmac("sha256", root).update("msp-session:v1:" + app.clientId + ":" + app.generation).digest("base64url") : root
}

export async function readTrialPair(clientId, target, environment = process.env) {
  const entry = (await readStore(environment, "msp"))?.apps[CLIENT_SECRET_KEYS[0]]
  const pair = target === "prepared" ? entry?.prepared : target === "previous" ? entry?.previous : null
  if (!pair || pair.clientId !== clientId || entry.trial?.target !== target || entry.confirmBy) throw new Error(STORAGE_ERROR)
  return { clientId, clientSecret: pair.value }
}
