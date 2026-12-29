/** Customer roles and their names. The API enforces the same rights in CustomerRoles.cs. */
export const CUSTOMER_ROLES = {
  "Customer.Viewer": "Viewer",
  "Customer.DeviceOperator": "Device operator",
  "Customer.LicenseManager": "License manager",
  "Customer.BillingReader": "Billing reader",
  "Customer.Admin": "Customer admin",
} as const

/** What each role allows inside its own customer. No customer role reaches another customer or the partner console. */
export const CUSTOMER_ROLE_RIGHTS: Record<keyof typeof CUSTOMER_ROLES, string> = {
  "Customer.Viewer": "View everything except Billing",
  "Customer.DeviceOperator": "View and change devices",
  "Customer.LicenseManager": "View and request licenses and Azure",
  "Customer.BillingReader": "View Billing",
  "Customer.Admin": "All rights for this customer",
}

const VIEWS = {
  devices: ["Customer.Viewer", "Customer.DeviceOperator", "Customer.Admin"],
  licenses: ["Customer.Viewer", "Customer.LicenseManager", "Customer.Admin"],
  users: ["Customer.Admin"],
  billing: ["Customer.BillingReader", "Customer.Admin"],
}

/** Which areas a role includes, apart from what is turned on for the customer. Licenses covers Azure and orders. Partner device operators work on devices only. */
export function customerCanView(roles: readonly string[], area: keyof typeof VIEWS) {
  return roles.some((role) => VIEWS[area].includes(role) || role === "Partner.Admin" || (area === "devices" && role === "Partner.DeviceOperator"))
}

export const outsideRole = "Your role does not include this area. Ask your administrator for access."

export const KNOWN_VALID_ROLES: readonly string[] = [
  ...Object.keys(CUSTOMER_ROLES),
  "Partner.Admin",
  "Partner.DeviceOperator",
]

export function hasOnlyKnownRoles(roles: string[] | undefined | null) {
  if (!roles || roles.length === 0) {
    return false
  }

  return roles.every((role) => KNOWN_VALID_ROLES.includes(role))
}

export function canManagePortalModules(roles: readonly string[] = []) {
  return roles.includes("Customer.Admin") && !roles.some(role => role.startsWith("Partner."))
}
