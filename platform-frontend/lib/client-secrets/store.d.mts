export type ClientSecretKey = "AZURE_AD_CLIENT_SECRET" | "PARTNER_CENTER_CLIENT_SECRET"
export const BOOTSTRAP_REVISION: string
export const CLIENT_SECRET_KEYS: ClientSecretKey[]
export function readCurrentClientSecret(name: ClientSecretKey, environment?: Record<string, string | undefined>): Promise<{ value: string; revision: string; clientId?: string }>
export function readCustomerApp(environment?: Record<string, string | undefined>): Promise<{ clientId?: string; clientSecret?: string; generation?: string }>
