export type CertificateCredential = {
  id: string
  name: string
  canRead: boolean
  canWrite: boolean
  actions: string[]
  customerIds: string[] | null
  /** Null: valid until it is revoked. */
  expiresAt: string | null
  revokedAt: string | null
  lastUsedAt: string | null
}

export type CertificateSettings = {
  customerCertificate?: { dnsNames: string[]; notAfter: string } | null
  certificate: { dnsNames: string[]; fingerprint: string; notAfter: string } | null
  issuer: string | null
  /** Caddy issues and renews this certificate by itself. */
  automatic: boolean
  internalDeployment?: boolean
  message: string | null
  deployment: {
    deploymentId: string
    state: "installing" | "installed" | "restored" | "failed"
    code: string
    fingerprint: string
    updatedAt: string
  } | null
  credentials: CertificateCredential[]
}

export function certificateWarning(expiry: string, now: number) {
  const days = Math.ceil((Date.parse(expiry) - now) / 86_400_000)
  if (days <= 0) return "Certificate expired. Replace it now."
  if (days <= 30) return `Certificate expires in ${days} ${days === 1 ? "day" : "days"}. Arrange a replacement.`
  return null
}

const outcomes = {
  installing: "Installation in progress",
  installed: "Certificate installed",
  restored: "Previous certificate restored. Check the certificate files before trying again.",
  failed: "Certificate unconfirmed. Ask the host administrator to check Caddy.",
}

/** The record keeps the outcome of the installation. The host can switch to another certificate afterwards. */
export function deploymentText({ certificate, deployment, automatic, internalDeployment }: Pick<CertificateSettings, "certificate" | "deployment" | "automatic" | "internalDeployment">) {
  if (!deployment) return "No certificate deployments recorded."
  if (internalDeployment && deployment.state === "installed") {
    if (!certificate) return "Internal certificate installed. The current certificate could not be checked."
    return automatic ? "Internal certificate installed. The server renews it automatically."
      : "Internal certificate installed, but no longer in use. The server now uses another certificate."
  }
  if (deployment.state !== "installed" || !certificate || certificate.fingerprint === deployment.fingerprint) return outcomes[deployment.state]
  return `Certificate installed, but no longer in use. The server now uses ${automatic ? "its internal certificate" : "another certificate"}.`
}

export const credentialLifetimes = [
  { days: 0, label: "Never" }, { days: 30, label: "In 30 days" }, { days: 90, label: "In 90 days" }, { days: 365, label: "In one year" },
] as const

export function credentialExpiry(days: number, now: number) {
  return days ? new Date(now + days * 86_400_000).toISOString() : null
}

export function credentialState(row: Pick<CertificateCredential, "revokedAt" | "expiresAt">, now: number) {
  return row.revokedAt ? "revoked" : row.expiresAt && Date.parse(row.expiresAt) <= now ? "expired" : "active"
}

export type CertificatePreview = {
  deploymentId: string
  expectedFingerprint: string
  certificate: NonNullable<CertificateSettings["certificate"]> & { issuer: string }
}

export function certificateFileError(file: File, key?: File) {
  if (!file?.size || file.size > 1_048_576) return "Choose a certificate file up to 1 MiB."
  if (key !== undefined && (!key?.size || key.size > 32768)) return "Choose an unencrypted PEM key up to 32 KiB."
  return ""
}

export async function uploadFiles(file: File, key: File | undefined, password: string) {
  if (key) return { chain: await file.text(), key: await key.text() }
  const pfx = await new Promise<string>((resolve, reject) => {
    const reader = new FileReader()
    reader.onerror = reject
    reader.onload = () => resolve(String(reader.result).split(",")[1])
    reader.readAsDataURL(file)
  })
  return { pfx, password }
}
