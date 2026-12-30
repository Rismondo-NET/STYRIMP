export const generalPath = "/api/v1/admin/general"
export type GeneralValues = { externalHostname: string; customerHostname: string; deviceChanges: boolean; backgroundJobs: boolean }
export type GeneralStatus = {
  values: GeneralValues
  revision: string | null
  pending: boolean
  recovering: boolean
  consoleAddress: string | null
  version: string | null
  automatic?: boolean
  dnsNames: string[] | null
  lastResult: { requestId: string; state: "applied" | "restored" | "busy" | "changed" | "customerDns" | "certificate" } | null
}

export function customerRedirects(status: GeneralStatus | null, staff = false) {
  if (!status?.consoleAddress || !status.values) return []
  const { externalHostname, customerHostname } = status.values
  const addresses = [status.consoleAddress.replace(/\/$/, "").toLowerCase()]
  for (const host of staff ? [externalHostname] : [externalHostname, customerHostname])
    if (host) addresses.push("https://" + host.toLowerCase())
  return addresses.map(origin => origin + (staff ? "/api/auth/callback/azure-ad" : "/api/customer-auth/callback/customer"))
}

export function hostError(host: string, address: string | null) {
  if (!host) return ""
  if (host.length > 253 || !host.includes(".") || /^[0-9.]+$/.test(host)
    || host.split(".").some(part => !/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(part)))
    return "Enter a full DNS name without a protocol, port or path."
  if (address && URL.canParse(address) && host === new URL(address).hostname) return "Leave this empty when both host names are the same."
  return ""
}

export function hostWarning(host: string, dnsNames: string[] | null) {
  if (!host) return ""
  if (!dnsNames) return "The console could not check the served certificate. Check its DNS names before saving."
  const wildcard = "*" + host.slice(host.indexOf("."))
  if (dnsNames.some(name => name.toLowerCase() === host || name.toLowerCase() === wildcard)) return ""
  return "The current certificate does not cover this name. Browsers may reject the connection. Replace the certificate in Settings > Certificate."
}

export function generalChange(status: GeneralStatus, values: GeneralValues) {
  return { revision: status.revision, values, confirmDeviceChanges: values.deviceChanges && !status.values.deviceChanges }
}
