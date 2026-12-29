export type Amount = { name: string; id?: string | null; total: number | null; cost?: number }
export type Usage = {
  month: string | null; months: string[]; dataThrough: string; billed: boolean; currency: string
  total: number | null; previousTotal: number | null; days: Amount[]; subscriptions: Amount[]; services: Amount[]
  markupPercent?: number | null; cost?: number; previousCost?: number | null
}

export function canLoadCosts(roles: readonly string[], azure: boolean, billing: boolean) {
  return roles.includes("Partner.Admin") || (azure && billing && (roles.includes("Customer.Admin") ||
    (roles.includes("Customer.BillingReader") && (roles.includes("Customer.Viewer") || roles.includes("Customer.LicenseManager")))))
}

export function dailyBars(values: number[]) {
  const high = Math.max(0, ...values)
  const low = Math.min(0, ...values)
  const scale = 100 / (high - low || 1)
  const zero = high * scale
  return { zero, bars: values.map(value => ({ y: zero - Math.max(value, 0) * scale, height: Math.abs(value) * scale })) }
}
