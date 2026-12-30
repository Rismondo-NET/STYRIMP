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
  checkedAt?: string | null
  changedAt: string | null
  expiresSoon: boolean
  expired: boolean
}

export type ClientSecretsResponse = {
  revision: string
  access?: { inventory: string | null; costs: string | null; customer: string | null; staffConfirmedAt?: string | null; staffConfirmationCurrent?: boolean; staffMembership?: "Member" | "Guest" | "Unknown" } | null
  rotationEnabled: boolean
  credentials: ClientSecretStatus[]
}

export const CLIENT_SECRET_LABELS: Record<ClientSecretKey, string> = {
  AZURE_AD_CLIENT_SECRET: "STYRIMP - MSP",
  CUSTOMER_PORTAL_CLIENT_SECRET: "STYRIMP - Customer Portal",
  PARTNER_CENTER_CLIENT_SECRET: "STYRIMP - Partner Center",
}
