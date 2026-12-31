import { adminAction, canPreview, type ChangePreview, kinds, kindKeys, type ChangeKind, type ChangeRequest, type ChangeStatus } from "@/lib/change-requests"
import { checklistFor } from "./change-request-checks"

const people = ["ava.richter", "ben.keller", "carla.moser", "dan.huber", "eva.gruber", "felix.bauer"]
const staff = { id: "user-preview-admin", name: "Robin Admin" }
const customers = [{ id: "cust-1", name: "Contoso Manufacturing", domain: "contoso.example" },
  { id: "cust-switcher-0", name: "Alpine Services", domain: "alpine.example" }]

const products = [
  { productId: "CFQ7TTC0LDPK:0001:CFQ7TTC0LH18", productTitle: "Microsoft 365 Business Premium", ownedSeats: 25, syncedAt: "2026-12-30T07:00:00Z" },
  { productId: "CFQ7TTC0LF8R:0001:CFQ7TTC0LFLZ", productTitle: "Exchange Online (Plan 1)", ownedSeats: 8, syncedAt: "2026-12-30T07:00:00Z" },
]

function build(index: number, kind: ChangeKind, status: ChangeStatus, customer = customers[0]): ChangeRequest {
  const person = `${people[index % people.length]}@${customer.domain}`
  const at = (days: number, hour = 9) => new Date(Date.UTC(2026, 11, 30 - days, hour, 10 + index)).toISOString()
  const license = kind.endsWith("_license")
  const row: ChangeRequest = {
    id: `00000000-0000-4000-8000-${String(index + 1).padStart(12, "0")}`, customerId: customer.id, customerName: customer.name,
    createdByUserId: index % 3 === 0 ? "user-preview-customer" : "user-other", createdByName: index % 3 === 0 ? "Ava Richter" : "Ben Keller",
    kind, status, subjectAddress: person, subjectName: null, containerAddress: null, containerName: null,
    productId: license ? products[0].productId : null, productTitle: license ? products[0].productTitle : null,
    note: index % 4 === 0 ? "Starts on 4 January." : null,
    decidedBy: null, decidedByName: null, decidedAt: null, reason: null, completedBy: null, completedByName: null, completedAt: null,
    confirmed: [], createdAt: at(index), updatedAt: at(index), checklist: checklistFor(kind),
  }
  const fields = kinds[kind].fields.map(field => field.key)
  if (kind === "create_user" || kind === "create_shared_mailbox") {
    row.subjectAddress = kind === "create_user" ? `new.colleague${index}@${customer.domain}` : `service${index}@${customer.domain}`
    row.subjectName = kind === "create_user" ? "New Colleague" : "Service desk"
  }
  if (fields.includes("containerAddress")) row.containerAddress = kind.includes("mailbox") ? `service@${customer.domain}` : `sales-team@${customer.domain}`
  if (kind === "create_distribution_group") { row.containerAddress = `projects${index}@${customer.domain}`; row.containerName = "Project team" }
  if (status !== "pending") { row.decidedBy = staff.id; row.decidedByName = staff.name; row.decidedAt = at(index - 0.1 > 0 ? index : 0, 11); row.updatedAt = row.decidedAt }
  if (status === "rejected") row.reason = "The address is already used by another person."
  if (status === "completed") {
    row.completedBy = staff.id; row.completedByName = staff.name; row.completedAt = at(0, 14); row.updatedAt = row.completedAt
    row.confirmed = row.checklist.map(item => item.code)
  }
  return row
}

/** Fictional requests and the answers of the API. Nothing leaves the browser. */
export function changeRequestsPreview(state: string | null, audience: "admin" | "customer"): (path: string, init?: RequestInit) => Promise<Response> {
  const start: [ChangeKind, ChangeStatus, number?][] = [
    ["assign_license", "pending"], ["create_user", "pending"], ["add_group_member", "approved"], ["create_shared_mailbox", "approved"],
    ["disable_user", "pending", 1], ["remove_license", "completed"], ["add_mailbox_member", "rejected"], ["create_distribution_group", "pending", 1],
    ["enable_user", "cancelled"], ["remove_group_owner", "completed", 1], ["add_group_owner", "approved", 1], ["remove_mailbox_member", "pending"],
  ]
  let rows: ChangeRequest[] = state === "empty" ? [] : state === "many"
    ? Array.from({ length: 130 }, (_, i) => build(i, kindKeys[i % kindKeys.length], (["pending", "approved", "completed", "rejected", "cancelled"] as const)[i % 5], customers[i % 2 ? 1 : 0]))
    : start.map(([kind, status, customer], index) => build(index, kind, status, customers[customer ?? 0]))
  const keys = new Map<string, ChangeRequest>()
  let reads = 0
  let lost = state === "retry"
  let lostAccess = false
  const reply = (status: number, message?: string) => message ? Response.json({ message }, { status }) : new Response(null, { status })

  return async (path, init) => {
    const url = new URL(path, "https://example.test")
    const method = init?.method ?? "GET"
    const parts = url.pathname.split("/").filter(Boolean)
    if (state === "denied" && method === "GET" && reads++ > 0) return reply(403)
    // Access ends with the first change: the action is refused and the list cannot be read afterwards.
    if (state === "action-lost") {
      if (method !== "GET") lostAccess = true
      if (lostAccess) return reply(403, method === "GET" ? undefined : "Your access to this customer has ended.")
    }
    if (state === "error" && method === "GET") return reply(503)
    if (method === "GET" && url.pathname.endsWith("/products")) return Response.json(state === "no-products" ? [] : products)
    if (method === "GET" && url.pathname.endsWith("/preview")) {
      const row = rows.find(item => adminAction(item, "preview") === url.pathname)
      if (!row || !canPreview(audience, row)) return reply(403)
      if (state === "preview-error") return reply(503)
      const product = products.find(item => item.productId === row.productId)
      const checks: ChangePreview["checks"] = []
      if (product) checks.push({ code: "subscription", status: "passed", message: `The saved inventory shows ${product.ownedSeats} purchased seats on active subscriptions.` })
      checks.push({ code: "directory", status: "unknown", message: row.kind === "assign_license" ? "Check the user’s usage location and verify a free seat in Microsoft 365."
        : row.kind === "remove_license" ? "Check for a direct assignment and review mailbox and file access."
        : row.kind === "create_user" ? "Verify the domain and confirm that the address is unused."
        : "Check directory roles and verify that another administrator would retain access." })
      return Response.json({
        impact: product ? "The purchased quantity would stay the same." : row.kind === "create_user" ?
          "The new account would have no license." : "New sign-ins would stop. Open sessions may continue for a while.",
        checks, manualStep: "Verify the customer tenant and address before making any change.", syncedAt: product?.syncedAt ?? null,
      } satisfies ChangePreview)
    }
    if (method === "GET") {
      const customer = audience === "customer" ? "cust-1" : url.searchParams.get("customerId")
      const search = url.searchParams.get("search")?.toLowerCase() ?? ""
      const kind = url.searchParams.get("kind")
      const scoped = rows.filter(row => (!customer || row.customerId === customer) && (!kind || row.kind === kind) &&
        [row.customerName, row.subjectAddress, row.subjectName, row.containerAddress, row.containerName, row.productTitle].join(" ").toLowerCase().includes(search))
        .sort((a, b) => b.createdAt.localeCompare(a.createdAt) || b.id.localeCompare(a.id))
      const counts = { all: scoped.length, pending: 0, approved: 0, completed: 0, rejected: 0, cancelled: 0 }
      for (const row of scoped) counts[row.status]++
      const status = url.searchParams.get("status")
      const wanted = status ? scoped.filter(row => row.status === status) : scoped
      const from = Number(url.searchParams.get("cursor") ?? 0)
      const items = wanted.slice(from, from + 50).map(row => audience === "customer" ? { ...row, decidedByName: null, completedByName: null } : row)
      if (state === "former" && audience === "admin") for (const item of items) item.authorCanRequest = false
      return Response.json({ items, counts, nextCursor: from + 50 < wanted.length ? String(from + 50) : null })
    }
    if (method === "POST" && parts.at(-1) === "change-requests") {
      const body = JSON.parse(String(init?.body))
      const previous = keys.get(body.clientKey)
      if (previous) return Response.json({ id: previous.id, status: previous.status })
      if (state === "conflict") return reply(409, "This request conflicts with an existing request. Refresh the list and check its status.")
      const customer = customers[0]
      const row = build(rows.length + 20, body.kind, "pending", customer)
      Object.assign(row, { subjectAddress: body.subjectAddress, subjectName: body.subjectName ?? null, containerAddress: body.containerAddress ?? null,
        containerName: body.containerName ?? null, note: body.note ?? null, createdByUserId: "user-preview-customer", createdByName: "Ava Richter",
        createdAt: new Date().toISOString(), updatedAt: new Date().toISOString() })
      const product = products.find(item => item.productId === body.productId)
      Object.assign(row, { productId: product?.productId ?? null, productTitle: product?.productTitle ?? null })
      rows = [row, ...rows]
      keys.set(body.clientKey, row)
      // The first answer is lost, as on a bad connection: the request exists, the browser never learns it.
      if (lost) { lost = false; return reply(503) }
      return Response.json({ id: row.id, status: row.status })
    }
    // The customer was suspended after the list was read: reading still works, every change is refused with the server's reason.
    if (state === "action-denied" && method !== "GET") return reply(403, "This customer is suspended. Ask your partner administrator to reactivate it before changing requests.")
    const id = parts.at(-1) === "withdraw" || parts.at(-1) === "decision" || parts.at(-1) === "complete" ? parts.at(-2) : parts.at(-1)
    const row = rows.find(item => item.id === id)
    if (!row) return reply(404, "Request not found. Refresh the list.")
    const now = new Date().toISOString()
    const stale = state === "stale" && method !== "GET"
    if (stale) { row.status = "cancelled"; row.updatedAt = now; return reply(409, "This request conflicts with an existing request. Refresh the list and check its status.") }
    const body = init?.body ? JSON.parse(String(init.body)) : {}
    if (method === "DELETE") {
      if (!["pending", "rejected", "cancelled"].includes(row.status)) return reply(409, "This request cannot be changed.")
      rows = rows.filter(item => item !== row)
    } else if (parts.at(-1) === "withdraw") {
      if (row.status !== "pending") return reply(409, "This request cannot be changed.")
      row.status = "cancelled"
    } else if (parts.at(-1) === "decision") {
      if (row.status !== body.expectedStatus) return reply(409, "The request status changed.")
      if (row.status !== "pending" && !(row.status === "approved" && body.action === "reject")) return reply(409, "This request cannot be changed.")
      if (body.action === "reject" && !body.reason?.trim()) return reply(400, "Give a reason of up to 500 characters only when rejecting a request.")
      row.status = body.action === "approve" ? "approved" : "rejected"
      Object.assign(row, { decidedBy: staff.id, decidedByName: staff.name, decidedAt: now, reason: body.action === "reject" ? body.reason.trim() : null })
    } else {
      const codes = row.checklist.map(item => item.code)
      if (row.status !== "approved") return reply(409, "This request cannot be changed.")
      if (codes.length !== body.confirmed?.length || !codes.every(code => body.confirmed.includes(code)))
        return reply(400, "Review and confirm every checklist item before completing the request.")
      Object.assign(row, { status: "completed", confirmed: codes, completedBy: staff.id, completedByName: staff.name, completedAt: now })
    }
    row.updatedAt = now
    return reply(204)
  }
}
