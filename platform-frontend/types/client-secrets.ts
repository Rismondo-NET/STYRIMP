export type ClientSecretKey = "AZURE_AD_CLIENT_SECRET" | "PARTNER_CENTER_CLIENT_SECRET" | "CUSTOMER_PORTAL_CLIENT_SECRET"

export type ClientSecretStatus = {
  key: ClientSecretKey
  revision?: string
  unreadable?: boolean
  installationAvailable?: boolean
  tenantId: string | null
  clientId: string | null
  configured: boolean
  source: "environment" | "override"
  expiresAt: string | null
  changedAt: string | null
  expiresSoon: boolean
  expired: boolean
}

export type ClientSecretsResponse = {
  revision: string
  rotationEnabled: boolean
  credentials: ClientSecretStatus[]
}

export const CLIENT_SECRET_LABELS: Record<ClientSecretKey, string> = {
  AZURE_AD_CLIENT_SECRET: "Entra sign-in and Microsoft Graph",
  CUSTOMER_PORTAL_CLIENT_SECRET: "Customer sign-in app",
  PARTNER_CENTER_CLIENT_SECRET: "Partner Center",
}
