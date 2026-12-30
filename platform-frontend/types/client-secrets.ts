export type ClientSecretKey = "AZURE_AD_CLIENT_SECRET" | "PARTNER_CENTER_CLIENT_SECRET" | "CUSTOMER_PORTAL_CLIENT_SECRET"

export type AppImpact = {
  customers: number
  staff?: number | null
  legacyStaff?: string[] | null
  restrictedLegacyStaff?: string[] | null
  recentSignIns?: number | null
  approved?: number | null
  deviceOperations?: number | null
  unknownDeviceOperations?: number | null
  costs?: boolean | null
  invoices?: boolean | null
}

export type ClientSecretStatus = {
  replacement?: {
    state: "none" | "prepared" | "active" | "finished" | "unreadable"
    originalUnreadable?: boolean
    preparedId?: string | null
    previousId?: string | null
    previousExpiry?: string | null
    confirmBy?: string | null
    provenUntil?: string | null
    trialError?: string | null
    preparedExpiry?: string | null
    preparedAt?: string | null
  } | null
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
