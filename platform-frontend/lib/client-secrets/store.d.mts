export type ClientSecretKey = "AZURE_AD_CLIENT_SECRET" | "PARTNER_CENTER_CLIENT_SECRET"
export const BOOTSTRAP_REVISION: string
export const CLIENT_SECRET_KEYS: ClientSecretKey[]
export function readCurrentClientSecret(name: ClientSecretKey, environment?: Record<string, string | undefined>): Promise<{ value: string; revision: string; clientId?: string }>
export function readCustomerApp(environment?: Record<string, string | undefined>): Promise<{ clientId?: string; clientSecret?: string; generation?: string }>
export type StaffApp = { clientId: string; clientSecret: string; generation?: string; activatedAt?: string; confirmBy?: string }
export function readMspApp(environment?: Record<string, string | undefined>): Promise<StaffApp>
export function staffSessionKey(app: StaffApp, environment?: Record<string, string | undefined>): string
export function readTrialPair(clientId: string, target: string, environment?: Record<string, string | undefined>): Promise<StaffApp>
