import { formatDateTime } from "./datetime.ts"

/** Change requests of customer people. The API contract is the section "Change requests" in docs/API.md. */
export type ChangeKind =
  | "assign_license" | "remove_license" | "create_user" | "disable_user" | "enable_user"
  | "create_shared_mailbox" | "add_mailbox_member" | "remove_mailbox_member" | "create_distribution_group"
  | "add_group_member" | "remove_group_member" | "add_group_owner" | "remove_group_owner"
export type ChangeStatus = "pending" | "approved" | "completed" | "rejected" | "cancelled"
export type ChangeCheck = { code: string; label: string }
export type ChangeRequest = {
  id: string; customerId: string; customerName: string; createdByUserId: string; createdByName?: string | null
  authorCanRequest?: boolean
  kind: ChangeKind; status: ChangeStatus
  subjectAddress: string; subjectName?: string | null; containerAddress?: string | null; containerName?: string | null
  productId?: string | null; productTitle?: string | null; note?: string | null
  decidedBy?: string | null; decidedByName?: string | null; decidedAt?: string | null; reason?: string | null
  completedBy?: string | null; completedByName?: string | null; completedAt?: string | null
  confirmed: string[]; createdAt: string; updatedAt: string; checklist: ChangeCheck[]
}
export type ChangeProduct = { productId: string; productTitle: string; ownedSeats: number; syncedAt: string }
export type ChangeCounts = Record<"all" | ChangeStatus, number>

export const statusLabels: Record<ChangeStatus, string> = {
  pending: "Waiting for approval", approved: "Approved, to do", completed: "Completed", rejected: "Rejected", cancelled: "Withdrawn",
}
/** What the customer reads: the partner does the work. */
export const customerStatusLabels: Record<ChangeStatus, string> = { ...statusLabels, approved: "Approved" }
export const statusTabs: Record<"all" | ChangeStatus, string> = {
  pending: "To approve", approved: "To do", completed: "Completed", rejected: "Rejected", cancelled: "Withdrawn", all: "All",
}
export const customerStatusTabs: Record<"all" | ChangeStatus, string> = { ...statusTabs, pending: "Waiting for approval", approved: "Approved" }
export const nextSteps: Record<ChangeStatus, string> = {
  pending: "Your partner will review the request.",
  approved: "Your partner still needs to make the change in Microsoft 365. Nothing has changed there yet.",
  completed: "Your partner has made the change. Contact them if it is missing.",
  rejected: "Check the reason before you send another request.",
  cancelled: "No further action is needed.",
}

type Field = {
  /** Which request field the input fills. */
  key: "subjectAddress" | "subjectName" | "containerAddress" | "containerName" | "productId"
  label: string
  /** The address is new, so reserved names are refused. */
  fresh?: boolean
  hint?: string
}
type Kind = { impact?: string; label: string; group: GroupKey; fields: Field[]; task: (row: ChangeRequest) => string; centre: "users" | "mailboxes" | "groups" }
export type GroupKey = "licenses" | "people" | "mailboxes" | "groups"

const person: Field = { key: "subjectAddress", label: "Email address of the person" }
const mailbox: Field = { key: "containerAddress", label: "Address of the shared mailbox" }
const group: Field = { key: "containerAddress", label: "Address of the distribution group" }
const license: Field = { key: "productId", label: "License" }
const name = (row: ChangeRequest) => row.subjectName || row.subjectAddress

export const kinds: Record<ChangeKind, Kind> = {
  assign_license: { label: "Give a person a license", group: "licenses", centre: "users", fields: [person, license],
    impact: "The person would gain access to the services included in this license.",
    task: row => `Assign ${row.productTitle ?? "the license"} to ${row.subjectAddress}.` },
  remove_license: { label: "Take a license from a person", group: "licenses", centre: "users", fields: [person, license],
    impact: "The person could lose access to services and data, including their mailbox and files.",
    task: row => `Remove ${row.productTitle ?? "the license"} from ${row.subjectAddress}.` },
  create_user: { label: "Add a new person", group: "people", centre: "users",
    fields: [{ key: "subjectAddress", label: "New email address", fresh: true }, { key: "subjectName", label: "Name of the person" }],
    impact: "The person could sign in after receiving their password, without access to licensed services.",
    task: row => `Create the user ${name(row)} with the address ${row.subjectAddress}. Do not assign a license.` },
  disable_user: { label: "Block a person from signing in", group: "people", centre: "users", fields: [person],
    impact: "The person could no longer sign in, but open sessions may continue for a while.",
    task: row => `Block sign-in for ${row.subjectAddress}.` },
  enable_user: { label: "Let a person sign in again", group: "people", centre: "users", fields: [person],
    task: row => `Allow ${row.subjectAddress} to sign in again.` },
  create_shared_mailbox: { label: "Create a shared mailbox", group: "mailboxes", centre: "mailboxes",
    fields: [{ key: "subjectAddress", label: "New mailbox address", fresh: true }, { key: "subjectName", label: "Name of the mailbox" }],
    task: row => `Create the shared mailbox ${name(row)} with the address ${row.subjectAddress}.` },
  add_mailbox_member: { label: "Give a person access to a shared mailbox", group: "mailboxes", centre: "mailboxes", fields: [person, mailbox],
    task: row => `Give ${row.subjectAddress} Full Access to the shared mailbox ${row.containerAddress}.` },
  remove_mailbox_member: { label: "Remove a person from a shared mailbox", group: "mailboxes", centre: "mailboxes", fields: [person, mailbox],
    task: row => `Remove the Full Access of ${row.subjectAddress} to the shared mailbox ${row.containerAddress}.` },
  create_distribution_group: { label: "Create a distribution group", group: "groups", centre: "groups",
    fields: [{ key: "subjectAddress", label: "Email address of the first owner" },
      { key: "containerAddress", label: "New group address", fresh: true }, { key: "containerName", label: "Name of the group" }],
    task: row => `Create the distribution group ${row.containerName ?? ""} with the address ${row.containerAddress} and make ${row.subjectAddress} its owner.` },
  add_group_member: { label: "Add a person to a distribution group", group: "groups", centre: "groups", fields: [person, group],
    task: row => `Add ${row.subjectAddress} to the distribution group ${row.containerAddress}.` },
  remove_group_member: { label: "Remove a person from a distribution group", group: "groups", centre: "groups", fields: [person, group],
    task: row => `Remove ${row.subjectAddress} from the distribution group ${row.containerAddress}.` },
  add_group_owner: { label: "Make a person an owner of a distribution group", group: "groups", centre: "groups", fields: [person, group],
    task: row => `Make ${row.subjectAddress} an owner of the distribution group ${row.containerAddress}.` },
  remove_group_owner: { label: "Remove an owner of a distribution group", group: "groups", centre: "groups", fields: [person, group],
    task: row => `Remove ${row.subjectAddress} as an owner of the distribution group ${row.containerAddress}.` },
}
export const kindKeys = Object.keys(kinds) as ChangeKind[]
export const kindFilter: Record<string, string> = Object.fromEntries(kindKeys.map(key => [key, kinds[key].label]))

export const groups: { key: GroupKey; label: string; detail: string }[] = [
  { key: "licenses", label: "Licenses", detail: "Give a license to a person or take it away." },
  { key: "people", label: "People", detail: "Add a person, or block or allow sign-in." },
  { key: "mailboxes", label: "Shared mailboxes", detail: "Create a mailbox or change who can use it." },
  { key: "groups", label: "Distribution groups", detail: "Create a group or change its members and owners." },
]
export const kindsOf = (group: GroupKey) => kindKeys.filter(key => kinds[key].group === group)

/** Only general pages that Microsoft documents. They carry no data of the customer. */
const centres = {
  users: { label: "Active users in the Microsoft 365 admin center", href: "https://go.microsoft.com/fwlink/p/?linkid=834822" },
  mailboxes: { label: "Mailboxes in the Exchange admin center", href: "https://admin.exchange.microsoft.com/#/mailboxes" },
  groups: { label: "Groups in the Exchange admin center", href: "https://admin.exchange.microsoft.com/#/groups" },
}
export const adminCentre = (kind: ChangeKind) => centres[kinds[kind].centre]

/** The address the request is about, and what else it concerns: the name of a new account, the license, the mailbox or the group. */
export const subjectOf = (row: ChangeRequest) => row.subjectAddress
export const aboutOf = (row: ChangeRequest) => (row.kind === "create_user" || row.kind === "create_shared_mailbox" ? row.subjectName : null) ??
  row.productTitle ?? row.containerName ?? row.containerAddress ?? ""
export const creatorOf = (row: ChangeRequest) => row.createdByName || "Not recorded"
export const isOpen = (row: ChangeRequest) => row.status === "pending" || row.status === "approved"

const reserved = ["admin", "administrator", "postmaster", "abuse", "hostmaster", "webmaster", "root"]
/** The server's rules, so a mistake shows while typing. The server still decides. */
export function addressProblem(value: string, fresh = false) {
  const text = value.trim().toLowerCase()
  if (!text) return ""
  const parts = text.split("@")
  if (parts.length !== 2 || !parts[0] || !parts[1]) return "Enter a full address such as name@example.test."
  const [local, domain] = parts
  if (text.length > 113) return "This address is too long."
  if (local.length > 64) return "The part before @ can have up to 64 characters."
  if (!/^[a-z0-9._-]+$/.test(local)) return "Use only letters, digits, dot, hyphen and underscore before @."
  if (local.startsWith(".") || local.endsWith(".") || local.includes("..")) return "The part before @ cannot start or end with a dot or contain two dots in a row."
  if (domain.length > 48 || !domain.includes(".")) return "Use a domain with a dot and up to 48 characters, for example example.test."
  if (!domain.split(".").every(label => label && /^[a-z0-9-]+$/.test(label) && !label.startsWith("-") && !label.endsWith("-")))
    return "The domain can use letters, digits and hyphens between dots."
  if (fresh && reserved.includes(local)) return `The name ${local} is reserved. Choose another.`
  return ""
}

export type Draft = Partial<Record<Field["key"] | "note", string>>
export const maxName = 120
export const maxNote = 500

export function textProblem(value: string) {
  return /[\u061c\u200e\u200f\u202a-\u202e\u2066-\u2069]|\p{Cc}/u.test(value.replace(/[\n\r\t]/g, ""))
    ? "Remove hidden direction or control characters." : ""
}

export function sentMessage(status: ChangeStatus) {
  return status === "pending" ? "Request sent. Your partner will review it. Nothing changes in Microsoft 365 before they make the change by hand."
    : "Request already received. Current status: " + customerStatusLabels[status] + "."
}

/** The first problem of each field, or none. */
export function draftProblems(kind: ChangeKind, draft: Draft): Partial<Record<Field["key"], string>> {
  const problems: Partial<Record<Field["key"], string>> = {}
  for (const field of kinds[kind].fields) {
    const value = (draft[field.key] ?? "").trim()
    if (field.key === "productId") continue
    if (field.key === "subjectName" || field.key === "containerName") {
      if (/[\p{Cf}\p{Cc}]/u.test(draft[field.key] ?? "")) problems[field.key] = "Remove hidden formatting or control characters from the name."
      else if (value.length > maxName) problems[field.key] = `Use up to ${maxName} characters.`
    } else problems[field.key] = addressProblem(value, field.fresh) || undefined
  }
  const subject = (draft.subjectAddress ?? "").trim().toLowerCase()
  const container = (draft.containerAddress ?? "").trim().toLowerCase()
  if (subject && subject === container && !problems.containerAddress) problems.containerAddress = "This must differ from the other address."
  return problems
}

/** Whether every field the kind needs is filled and valid. */
export function draftComplete(kind: ChangeKind, draft: Draft) {
  const problems = draftProblems(kind, draft)
  return kinds[kind].fields.every(field => (draft[field.key] ?? "").trim() && !problems[field.key]) && !textProblem(draft.note ?? "") && (draft.note ?? "").length <= maxNote
}

/** The body to send. Only the fields the kind uses are included, so no extra property is rejected. */
export function requestBody(kind: ChangeKind, draft: Draft, clientKey: string) {
  const body: Record<string, string> = { clientKey, kind }
  for (const field of kinds[kind].fields) {
    const value = (draft[field.key] ?? "").trim()
    body[field.key] = field.key.endsWith("Address") ? value.toLowerCase() : value
  }
  if (draft.note?.trim()) body.note = draft.note.trim()
  return body
}

/** A retry keeps its key. A changed request needs a new one, because the server refuses a key with other content. */
export function keyFor(previous: { signature: string; key: string } | undefined, kind: ChangeKind, draft: Draft, make: () => string) {
  const signature = JSON.stringify(requestBody(kind, draft, ""))
  return previous?.signature === signature ? previous : { signature, key: make() }
}

export function toolRoot(variant: "customer" | "admin", customerId?: string) {
  return variant === "admin" ? "/api/v1/admin/change-requests" : `/api/v1/customers/${encodeURIComponent(customerId ?? "")}/change-requests`
}
export const adminAction = (row: Pick<ChangeRequest, "customerId" | "id">, action: "decision" | "complete" | "preview" | "") =>
  `/api/v1/admin/customers/${encodeURIComponent(row.customerId)}/change-requests/${encodeURIComponent(row.id)}${action ? "/" + action : ""}`

export function impactOf(audience: "admin" | "customer", row: ChangeRequest) {
  return audience === "admin" && isOpen(row) ? kinds[row.kind].impact : undefined
}

export const suspendedRequest = "This customer is suspended. Reactivate it before changing its requests."
export type ImpactDetail = { message: string; warning?: boolean }

export async function readPreview(row: ChangeRequest, send: (path: string, init?: RequestInit) => Promise<Response>, signal: AbortSignal): Promise<ImpactDetail | null> {
  if (!isOpen(row) || (row.kind !== "assign_license" && row.kind !== "disable_user")) return null
  const unavailable = { message: "Could not read the saved details. Reopen this request to try again.", warning: true }
  try {
    const response = await send(adminAction(row, "preview"), { cache: "no-store", signal })
    if (response.status === 403 && (await response.json())?.message === suspendedRequest)
      return { message: suspendedRequest, warning: true }
    if (response.status === 404 || response.status === 409)
      return { message: "This request is no longer open. Refresh the list.", warning: true }
    if (!response.ok) return unavailable
    const data = await response.json()
    if (row.kind === "assign_license") {
      const { inventory, purchasedSeats, syncedAt } = data
      if (inventory === "failed") return { message: "The last license sync failed. Retry the sync or check the subscription in Partner Center." }
      if (inventory === "missing") return { message: "No seat count is available for this product. Sync licenses and check the subscription." }
      if (inventory === "stale") return { message: "The license inventory is out of date. Sync licenses before checking seats." }
      if (inventory !== "current" || !Number.isSafeInteger(purchasedSeats) || purchasedSeats < 1 ||
        typeof syncedAt !== "string" || !formatDateTime(syncedAt, "")) return unavailable
      return { message: `Partner Center showed ${purchasedSeats} purchased ${purchasedSeats === 1 ? "seat" : "seats"} on ${formatDateTime(syncedAt)}. Check how many seats are free in Microsoft 365.` }
    }

    const { matchesAuthor, administrator, authorAddressMissing = false, administratorAddressMissing = false } = data
    if (typeof matchesAuthor !== "boolean" || ![null, "last", "oneOfMany"].includes(administrator) ||
      typeof authorAddressMissing !== "boolean" || typeof administratorAddressMissing !== "boolean") return unavailable
    const who = matchesAuthor ? "the request author" : ""
    const admin = administrator === "last" ? "the customer’s last approved STYRIMP administrator" :
      administrator === "oneOfMany" ? "an approved STYRIMP administrator for this customer" : ""
    const matched = [who, admin].filter(Boolean).join(" and ")
    const missing = [authorAddressMissing && "the request author", administratorAddressMissing && "at least one approved administrator"].filter(Boolean).join(" and ")
    if (!matched && !missing) return null
    const warnings = []
    if (matched) warnings.push(`This address matches ${matched}.`)
    if (missing) warnings.push(`STYRIMP has no saved address for ${missing}.`)
    const next = administrator === "last" ? "Do not block sign-in until another administrator has access." :
      administratorAddressMissing && "Check in Microsoft 365 that another administrator keeps access."
    const confirm = administrator !== "last" && (matched || authorAddressMissing) &&
      "Confirm the account with the customer before blocking sign-in."
    return { message: [...warnings, next, confirm].filter(Boolean).join(" "), warning: true }
  } catch {
    return unavailable
  }
}

export type View = { status: string; search: string; kind: string }
export function changeView(view?: Partial<Record<keyof View, string | null>>): View {
  return {
    status: view?.status && Object.hasOwn(statusTabs, view.status) ? view.status : "all",
    search: view?.search?.slice(0, 256) ?? "", kind: view?.kind && Object.hasOwn(kinds, view.kind) ? view.kind : "",
  }
}
/** The API treats a missing status as all. */
export function pageQuery(view: View, customerId?: string) {
  const params = new URLSearchParams()
  if (view.status !== "all") params.set("status", view.status)
  if (view.search.trim()) params.set("search", view.search.trim())
  if (view.kind) params.set("kind", view.kind)
  if (customerId) params.set("customerId", customerId)
  return params.toString()
}
export const emptyCounts: ChangeCounts = { all: 0, pending: 0, approved: 0, completed: 0, rejected: 0, cancelled: 0 }

/** Whether the row on the server is still the one the person read. */
export function unchanged(read: ChangeRequest, now?: ChangeRequest) {
  return Boolean(now && now.status === read.status && now.updatedAt === read.updatedAt)
}
export const allChecked = (row: ChangeRequest, ticked: readonly string[] = []) =>
  row.checklist.length > 0 && row.checklist.every(item => ticked.includes(item.code))
