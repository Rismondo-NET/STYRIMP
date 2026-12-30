export function consentAddress(tenantId: string | undefined, clientId: string | null | undefined) {
  const guid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
  // Older customers can have the tenant ID without dashes or in brackets.
  const tenant = tenantId?.trim().replace(/^\{(.*)\}$|^\((.*)\)$/, "$1$2").replace(/^([0-9a-f]{8})([0-9a-f]{4})([0-9a-f]{4})([0-9a-f]{4})([0-9a-f]{12})$/i, "$1-$2-$3-$4-$5")
  if (!tenant || !clientId || !guid.test(tenant) || !guid.test(clientId)) return null
  return `https://login.microsoftonline.com/${tenant}/adminconsent?client_id=${clientId}`
}

export type CustomerAccessSummary = { id: string; name: string; oldestPendingAt: string | null; signInUnavailable?: boolean }
export type SignInCustomer = Omit<CustomerAccessSummary, "signInUnavailable"> & {
  status: string; enabled: boolean; paused: boolean
  lastSignInSeen?: string | null; lastRequestSeen?: string | null; hasGuestAccounts?: boolean; hasCustomerAccounts?: boolean
  pending: number; approved: number; guests: number; suspendedGuests: number
}
export function confirmationChanged(previous: SignInCustomer, clientId: string | null | undefined, settings: SignInSettings) {
  const current = settings.customers.find(c => c.id === previous.id)
  return !current || clientId !== settings.clientId || previous.enabled !== current.enabled ||
    previous.approved !== current.approved || previous.status !== current.status || previous.paused !== current.paused
}

export type SignInSettings = {
  clientId?: string | null; appProblem?: "unreadable" | "storage" | "missing" | null
  configured: boolean; pending: number; newGuests: boolean; paused: boolean; customers: SignInCustomer[]
}
export type Person = {
  id: string; customerId: string; customer: string; tenantId: string; objectId: string; userId: string | null
  displayName: string | null; email: string | null; status: State; role: string | null; guestBlocked: boolean
  wasGuest: boolean; /** The extra right to request changes. Only for people with their own organisation's account. */ mayRequestChanges: boolean; revision: string; requestedAt: string; lastSignInAt: string | null; decidedAt: string | null
}
export type Page = { items: Person[]; counts: Partial<Record<State, number>>; more: boolean }
export type Guest = { id: string; displayName: string; email: string; entraOid: string; suspendedAt: string | null }
export type GuestRow = Guest & { customerId: string; customer: string; customerStatus: string; paused: boolean }
export function guestChange(guest: GuestRow) {
  if (guest.suspendedAt && (guest.paused || guest.customerStatus !== "active")) return null
  return { suspended: !guest.suspendedAt, expectedSuspendedAt: guest.suspendedAt }
}
export type State = "Pending" | "Approved" | "Suspended" | "Rejected" | "Revoked"
export const categories = { Pending: "Pending", Approved: "Approved", Suspended: "Suspended", Closed: "Rejected and revoked" }
export const roles: Record<string, [string, string]> = {
  "Customer.Viewer": ["Viewer", "View devices, licenses, prices, Azure and orders."],
  "Customer.DeviceOperator": ["Device operator", "Upload, move and remove devices."],
  "Customer.LicenseManager": ["License manager", "View prices and request licenses and Azure subscriptions."],
  "Customer.BillingReader": ["Billing reader", "View billing information."],
  "Customer.Admin": ["Customer administrator", "Manage all enabled areas, see the people of this customer and choose portal modules."],
}
export const changeRight = {
  label: "May request changes",
  detail: "Lets this person ask your partner for changes to users, licenses, shared mailboxes and distribution groups. It is not a role: the person still needs one above to open the portal. Your partner makes each change by hand.",
}
/** What approve and change-role send. A change of role keeps the current role when only the right changes. The flag is always explicit, so it needs the revision. */
export function assignment(person: Pick<Person, "role" | "mayRequestChanges">, action: "approve" | "change-role", role: string, grant: boolean | undefined) {
  const right = grant ?? Boolean(person.mayRequestChanges)
  const chosen = role || (action === "change-role" ? person.role ?? "" : "")
  const changed = action === "approve" ? Boolean(chosen) : Boolean(chosen) && (chosen !== person.role || right !== Boolean(person.mayRequestChanges))
  return { role: chosen, mayRequestChanges: right, valid: changed }
}
export const decisions = {
  approve: ["Approve request", "Only the selected role applies to this customer."],
  reject: ["Reject request", "This person cannot request access again until you allow it."],
  "change-role": ["Change role", "The new role replaces the current role at once."],
  suspend: ["Suspend access", "This person loses portal access until you reactivate it."],
  reactivate: ["Reactivate access", "The existing role applies again when customer sign-in is available."],
  revoke: ["Revoke access", "Remove the role. A new approval is required for access. Guest access stays blocked if previously transferred. To give back guest sign-in, use Return to guest sign-in instead."],
  "allow-request": ["Allow another request", "Move this person back to Pending. They still need approval."],
  "return-to-guest": ["Return to guest sign-in", "Revoke customer sign-in and restore the previous guest sign-in and its Entra permissions, including any staff access. A guest suspension still applies."],
}
export type Action = keyof typeof decisions
export function availableActions(person: Pick<Person, "status" | "guestBlocked">, customer: SignInCustomer | undefined, configured: boolean, busy: boolean): Action[] {
  if (busy || !configured || !customer) return []
  const open = !customer.paused && customer.status === "active"
  switch (person.status) {
    case "Pending": return open ? ["approve", "reject"] : ["reject"]
    case "Approved": {
      const actions: Action[] = open ? ["change-role", "suspend", "revoke"] : ["suspend", "revoke"]
      if (open && person.guestBlocked) actions.push("return-to-guest")
      return actions
    }
    case "Suspended": return open ? ["reactivate", "revoke"] : ["revoke"]
    case "Rejected": case "Revoked": return ["allow-request"]
    default: return []
  }
}

export const signInPath = "/api/v1/admin/customer-sign-in"
export async function read<T>(request: typeof fetch, path: string, signal?: AbortSignal): Promise<T> {
  const response = await request(signInPath + path, { cache: "no-store", signal })
  if (!response.ok) throw new Error(response.status === 403 ? "denied" : "failed")
  return response.json()
}
export function post(request: typeof fetch, path: string, body: object) {
  return request(path, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) })
}
