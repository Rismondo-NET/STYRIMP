import type { ClientSecretsResponse } from "../../types/client-secrets"

export function buildClientSecretsFixture(state?: string | null): ClientSecretsResponse {
  const configured = state === "configured"
  // Stable across server rendering and hydration; still relative to the current day.
  const now = Math.floor(Date.now() / 86_400_000) * 86_400_000
  return {
    access: { staffConfirmedAt: configured ? new Date(now).toISOString() : null,
      staffMembership: state === "guest" ? "Guest" : configured ? "Member" : "Unknown", inventory: new Date(now).toISOString(), costs: null, customer: configured ? new Date(now - 3600000).toISOString() : null },
    revision: "preview-revision-1", rotationEnabled: state !== "disabled",
    credentials: [
      { key: "AZURE_AD_CLIENT_SECRET", installationAvailable: true, tenantId: "00000000-0000-0000-0000-000000000001", clientId: "00000000-0000-0000-0000-000000000002", configured: true, source: "environment", expiresAt: null, changedAt: null, expiresSoon: false, expired: false },
      { key: "PARTNER_CENTER_CLIENT_SECRET", installationAvailable: true, checkedAt: new Date(now - 86400000).toISOString(), tenantId: "00000000-0000-0000-0000-000000000003", clientId: "00000000-0000-0000-0000-000000000004", configured: true, source: "override", expiresAt: new Date(now + (state === "expired" ? -2 : state === "expiring" ? 12 : 120) * 86_400_000).toISOString(), changedAt: new Date(now - 20 * 86_400_000).toISOString(), expiresSoon: state === "expiring", expired: state === "expired" },
      { key: "CUSTOMER_PORTAL_CLIENT_SECRET", tenantId: "00000000-0000-0000-0000-000000000001", clientId: configured ? "00000000-0000-0000-0000-000000000005" : null, configured, unreadable: state === "unreadable",
        revision: "preview-customer-1", installationAvailable: false, source: configured ? "override" : "environment", expiresAt: configured ? new Date(now + 90 * 86_400_000).toISOString() : null, changedAt: configured ? new Date(now - 10 * 86_400_000).toISOString() : null, expiresSoon: false, expired: false },
    ],
  }
}

// Synthetic transport: reads and replacements never leave the preview.
export function createClientSecretsFixtureRequest(initial: ClientSecretsResponse, state?: string | null): typeof fetch {
  let status = structuredClone(initial)
  let conflictReturned = false
  const previous = new Map<string, ClientSecretsResponse["credentials"][number]>()
  return async (input, init) => {
    const path = new URL(String(input), "http://preview.invalid").pathname
    const base = "/api/v1/admin/client-secrets"
    if (path === base && (!init?.method || init.method === "GET")) return Response.json(status)
    if (path === "/api/msp-app-trial" && init?.method === "POST") {
      const app = status.credentials[0]
      if (!app.replacement || JSON.parse(String(init.body)).expectedRevision !== app.revision)
        return Response.json({ message: "Reload the app settings." }, { status: 409 })
      app.replacement.provenUntil = new Date(Date.now() + 900000).toISOString()
      app.revision += "-trial"
      return Response.json({ settings: status })
    }
    const [key, mode, step] = path.slice(base.length + 1).split("/")
    if (!path.startsWith(`${base}/`) || init?.method !== (mode ? "POST" : "PUT") || (mode && !["installation", "expiry", "check", "app"].includes(mode)) || !status.credentials.some(item => item.key === key)) return Response.json({ message: "No fixture is available for this preview action." }, { status: 404 })
    if (!status.rotationEnabled) return Response.json({ message: "Credential replacement is unavailable." }, { status: 503 })
    const body = JSON.parse(String(init.body))
    if ((!mode && !body.value?.trim()) || (!mode && !(Date.parse(body.expiresAt) > Date.now()))) return Response.json({ message: "Enter a replacement secret and an expiry date in the future." }, { status: 400 })
    const customer = key === "CUSTOMER_PORTAL_CLIENT_SECRET"
    const current = status.credentials.find(item => item.key === key)!
    if (customer && !mode && !body.clientId) return Response.json({ message: "Enter the customer client ID." }, { status: 400 })
    if (state === "conflict" && !conflictReturned) {
      conflictReturned = true
      if (customer) current.revision = "preview-customer-conflict"
      else status.revision = "preview-revision-conflict"
    }
    if (body.expectedRevision !== (current.revision ?? status.revision)) return Response.json({ message: "Client secrets changed since this page loaded. Review the latest status and try again." }, { status: 409 })
    if (state === "validation-error" && mode !== "expiry") return Response.json({ message: "The replacement could not authenticate. Check the secret value in Entra and try again." }, { status: 400 })
    if (mode === "app") {
      const now = new Date().toISOString()
      const replacement = current.replacement
      if (key === "AZURE_AD_CLIENT_SECRET" && ["switch", "back"].includes(step) && !replacement?.provenUntil)
        return Response.json({ message: "Run the trial sign-in first." }, { status: 409 })
      if (step === "prepare") {
        if (status.credentials.some(c => c.clientId === body.clientId || c.replacement?.preparedId === body.clientId))
          return Response.json({ message: "Use a different client ID for each app." }, { status: 400 })
        current.replacement = { state: "prepared", preparedId: body.clientId, preparedExpiry: body.expiresAt, preparedAt: now }
      } else if (step === "switch") {
        previous.set(key, { ...current, replacement: null })
        Object.assign(current, { clientId: replacement?.preparedId, expiresAt: replacement?.preparedExpiry, changedAt: now,
          checkedAt: null, source: "override", installationAvailable: false, expired: false, expiresSoon: false,
          replacement: { state: "active", previousId: current.clientId, previousExpiry: current.expiresAt } })
      } else if (step === "back") {
        Object.assign(current, previous.get(key), { changedAt: now, checkedAt: null })
        previous.delete(key)
      } else if (step === "finish" || step === "discard") {
        current.replacement = step === "finish" ? { state: "finished" } : null
        previous.delete(key)
      }
      if (step !== "review") current.revision = (current.revision ?? status.revision) + "-next"
      const impact = key === "AZURE_AD_CLIENT_SECRET" ? { customers: 0, staff: 14 } : customer ? { customers: 8, approved: 24 } : { customers: 12, deviceOperations: state === "blocked" ? 1 : 0, unknownDeviceOperations: 2, costs: true, invoices: false }
      return Response.json({ settings: status, impact })
    }
    if (mode === "check") {
      current.checkedAt = new Date().toISOString()
      return Response.json(status)
    }
    if (customer) {
      current.revision += "-next"
      current.clientId = mode === "installation" ? null : body.clientId ?? current.clientId
      current.configured = !!current.clientId
      current.unreadable = false
    }
    status = { ...status, revision: customer ? status.revision : `${status.revision}-next`, credentials: status.credentials.map(item => item.key !== key ? item
      : mode === "installation" ? { ...item, source: "environment", expiresAt: null, changedAt: null, expired: false, expiresSoon: false }
      : { ...item, configured: true, source: mode === "expiry" ? item.source : "override", checkedAt: mode === "expiry" ? item.checkedAt : new Date().toISOString(), expiresAt: body.expiresAt, changedAt: mode === "expiry" ? item.changedAt : new Date().toISOString(), expired: Date.parse(body.expiresAt) <= Date.now(), expiresSoon: Date.parse(body.expiresAt) - Date.now() <= 30 * 86_400_000 }) }
    return Response.json(status)
  }
}
