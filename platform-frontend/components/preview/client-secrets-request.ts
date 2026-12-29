import type { ClientSecretsResponse } from "../../types/client-secrets"

export function buildClientSecretsFixture(state?: string | null): ClientSecretsResponse {
  // Stable across server rendering and hydration; still relative to the current day.
  const now = Math.floor(Date.now() / 86_400_000) * 86_400_000
  return {
    revision: "preview-revision-1", rotationEnabled: state !== "disabled",
    credentials: [
      { key: "AZURE_AD_CLIENT_SECRET", tenantId: "00000000-0000-0000-0000-000000000001", clientId: "00000000-0000-0000-0000-000000000002", configured: true, source: "environment", expiresAt: null, changedAt: null, expiresSoon: false, expired: false },
      { key: "PARTNER_CENTER_CLIENT_SECRET", tenantId: "00000000-0000-0000-0000-000000000003", clientId: "00000000-0000-0000-0000-000000000004", configured: true, source: "override", expiresAt: new Date(now + (state === "expired" ? -2 : state === "expiring" ? 12 : 120) * 86_400_000).toISOString(), changedAt: new Date(now - 20 * 86_400_000).toISOString(), expiresSoon: state === "expiring", expired: state === "expired" },
    ],
  }
}

// Synthetic transport: reads and replacements never leave the preview.
export function createClientSecretsFixtureRequest(initial: ClientSecretsResponse, state?: string | null): typeof fetch {
  let status = structuredClone(initial)
  let conflictReturned = false
  return async (input, init) => {
    const path = new URL(String(input), "http://preview.invalid").pathname
    const base = "/api/v1/admin/client-secrets"
    if (path === base && (!init?.method || init.method === "GET")) return Response.json(status)
    const [key, mode] = path.slice(base.length + 1).split("/")
    if (!path.startsWith(`${base}/`) || init?.method !== (mode ? "POST" : "PUT") || (mode && !["installation", "expiry"].includes(mode)) || !status.credentials.some(item => item.key === key)) return Response.json({ message: "No fixture is available for this preview action." }, { status: 404 })
    if (!status.rotationEnabled) return Response.json({ message: "Credential replacement is unavailable." }, { status: 503 })
    const body = JSON.parse(String(init.body))
    if ((!mode && !body.value?.trim()) || (mode !== "installation" && !(Date.parse(body.expiresAt) > Date.now()))) return Response.json({ message: "Enter a replacement secret and an expiry date in the future." }, { status: 400 })
    if (state === "conflict" && !conflictReturned) {
      conflictReturned = true
      status.revision = "preview-revision-conflict"
    }
    if (body.expectedRevision !== status.revision) return Response.json({ message: "Client secrets changed since this page loaded. Review the latest status and try again." }, { status: 409 })
    if (state === "validation-error" && mode !== "expiry") return Response.json({ message: "The replacement could not authenticate. Check the secret value in Entra and try again." }, { status: 400 })
    status = { ...status, revision: `${status.revision}-next`, credentials: status.credentials.map(item => item.key !== key ? item
      : mode === "installation" ? { ...item, source: "environment", expiresAt: null, changedAt: null, expired: false, expiresSoon: false }
      : { ...item, configured: true, source: "override", expiresAt: body.expiresAt, changedAt: mode === "expiry" ? item.changedAt : new Date().toISOString(), expired: false, expiresSoon: Date.parse(body.expiresAt) - Date.now() <= 30 * 86_400_000 }) }
    return Response.json(status)
  }
}
