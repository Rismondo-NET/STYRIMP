import { externalSteps, type Confirmation, type EndServiceReport } from "../../lib/end-service.ts"
import { customerExport, customerPage } from "./customer-page.ts"
import { addTag, maxTags, sameTags, sortTags } from "../../lib/customer-tags.ts"
import type { Customer } from "../../lib/billing"
import { softwareFixture } from "./software.ts"
import { CUSTOMER_ROLES } from "../../lib/roles.ts"
import type { CustomerListItem, CustomerProvisionedUser } from "../../types/customers"

// Each preview owns its synthetic data. No request leaves this in-memory transport.
export function createCustomerFixtureRequest(
  initialCustomers: CustomerListItem[],
  initialUsers: Record<string, CustomerProvisionedUser[]>,
  pricing?: Customer[],
): typeof fetch {
  const confirmations = new Map<string, Confirmation[]>()
  const customers = structuredClone(initialCustomers)
  for (const customer of customers) Object.assign(customer, { disabledModules: ["licenses"] })
  function connection(item: CustomerListItem, state: string) {
    const linked = state !== "not_configured"
    const problem = state === "needs_attention" ? "The FLYTIMP credential has expired or was revoked. Replace it." : null
    const fixture = softwareFixture()
    return {
      ...fixture, customerId: item.id, name: item.name, tenantId: item.tenantId, status: item.status,
      linked, state, ready: linked && !problem, showToCustomer: !!problem,
      baseUrl: linked ? fixture.baseUrl : null, flytimpCustomerName: linked ? item.name : null,
      summaryAt: linked ? fixture.summaryAt : null, lastAttemptAt: linked ? fixture.summaryAt : null,
      credentialExpiresAt: linked ? fixture.credentialExpiresAt : null,
      readyReason: linked ? problem : "Set up FLYTIMP for this customer first.",
      userErrorReason: state === "unavailable" ? "Could not read the FLYTIMP report. Try again later." : problem,
    }
  }
  const states = ["ready", "ready", "not_configured", "needs_attention", "unavailable"]
  const software = new Map(customers.map((item, index) => [item.id, connection(item, states[index] ?? "not_configured")]))
  const users = structuredClone(initialUsers)
  // Staff labels live apart from the customers: only the partner list, the tag routes and the export carry them.
  const tags = new Map(customers.map((item, index) => [item.id, index % 3 === 0 ? ["Gold", "Vienna"] : index % 3 === 1 ? ["Gold"] : []]))
  const tagged = () => customers.map(item => ({ ...item, tags: tags.get(item.id) ?? [] }))
  const error = (message: string, status = 400) => Response.json({ message }, { status })

  return async (input, init) => {
    const path = new URL(String(input), "http://preview.invalid").pathname
    const method = init?.method || "GET"
    const body = typeof init?.body === "string" ? JSON.parse(init.body) : {}
    const withVisibility = (link: ReturnType<typeof connection>) => ({
      ...link, portalVisible: link.showToCustomer && customers.some(item => item.id === link.customerId && item.status === "active"),
    })
    if (path === "/api/v1/admin/customers/page" && pricing) {
      performance.mark(String(input))
      return customerPage(tagged(), pricing, new URL(String(input), "http://preview.invalid").searchParams)
    }
    if (path === "/api/v1/admin/customers/export" && pricing) {
      return customerExport(tagged(), pricing, new URL(String(input), "http://preview.invalid").searchParams)
    }
    if (path === "/api/v1/admin/customers/tags" && method === "GET") {
      const use = new Map<string, number>()
      for (const list of tags.values()) for (const tag of list) use.set(tag, (use.get(tag) ?? 0) + 1)
      return Response.json({ items: [...use].map(([name, count]) => ({ name, customers: count })).sort((a, b) => a.name.localeCompare(b.name)) })
    }
    const tagRoute = path.match(/^\/api\/v1\/admin\/customers\/([^/]+)\/tags$/)
    if (tagRoute && method === "PUT") {
      const own = tags.get(tagRoute[1])
      if (!own) return error("This customer is unavailable. Choose another customer.", 404)
      if (!Array.isArray(body.original) || !Array.isArray(body.tags)) return error("Reload the page to include the original tags.")
      if (!sameTags(own, body.original)) return Response.json({ message: "The tags changed in the meantime. Check them and save again.", tags: own }, { status: 409 })
      const inUse = [...tags.values()].flat()
      let next: string[] = []
      for (const text of body.tags) {
        const result = addTag(next, String(text), inUse)
        if (result.error !== null && !result.error.includes("already on")) return error(result.error)
        if (result.tags !== null) next = result.tags
      }
      if (next.length > maxTags) return error("Choose up to 10 tags.")
      tags.set(tagRoute[1], sortTags(next))
      return Response.json({ id: tagRoute[1], tags: tags.get(tagRoute[1]) })
    }
    if (path.startsWith("/api/v1/admin/flytimp")) performance.mark(String(input))
    if (path === "/api/v1/admin/flytimp/page") {
      const params = new URL(String(input), "http://preview.invalid").searchParams
      const search = params.get("search")?.trim().toLowerCase() ?? ""
      const view = params.get("view")
      const all = [...software.values()].map(withVisibility).map(row => ({ ...row, id: row.customerId }))
      const counts: Record<string, number> = { "": 0 }
      const usage = new Map<string, number>()
      const rows = all.filter(row => {
        counts[row.state] ??= 0
        if (row.baseUrl) usage.set(row.baseUrl, (usage.get(row.baseUrl) ?? 0) + 1)
        if (![row.name, row.tenantId, row.baseUrl, row.flytimpCustomerName].some(value => value?.toLowerCase().includes(search))) return false
        counts[""]++
        counts[row.state]++
        return !view || row.state === view
      })
      const addresses = [...usage.keys()].sort((a, b) => usage.get(b)! - usage.get(a)! || a.localeCompare(b)).slice(0, 10)
      const sort = params.get("sort") || "customer"
      const value = (row: typeof rows[number]) => ({
        customer: row.name, workspace: row.flytimpCustomerName, address: row.baseUrl, expiry: row.credentialExpiresAt,
        report: row.summaryAt, visible: row.portalVisible ? "Visible" : row.showToCustomer ? "Hidden while suspended" : "Hidden",
        state: row.state === "ready" ? "Connected" : row.state,
      } as Record<string, string | null>)[sort]
      const direction = params.get("direction") === "desc" ? -1 : 1
      rows.sort((a, b) => Number(!value(a)) - Number(!value(b)) || direction * (value(a) ?? "").localeCompare(value(b) ?? "") || a.id.localeCompare(b.id))
      const start = Number(params.get("cursor"))
      return Response.json({ items: rows.slice(start, start + 50), total: rows.length, counts, addresses,
        linked: all.find(row => row.id === params.get("customerId")) ?? null, nextCursor: start + 50 < rows.length ? String(start + 50) : null })
    }
    if (path === "/api/v1/admin/flytimp") return Response.json([...software.values()].map(withVisibility))
    if (path === "/api/v1/admin/customers/verify" && method === "POST") {
      const name = body.tenantId?.endsWith("000005") ? "Cedar Logistics" : body.tenantId?.endsWith("000004") ? "Fabrikam Services" : "Preview customer"
      return /^[\da-f-]{36}$/i.test(body.tenantId) ? Response.json({ name }) : error("Enter a valid Microsoft Entra tenant ID.")
    }
    if (path === "/api/admin/customers") {
      if (method === "GET") return Response.json(customers)
      if (method !== "POST") return error("This preview action is unavailable.", 405)
      if (!body.name?.trim()) return error("Enter a customer name.")
      if (!/^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/i.test(body.tenantId)) return error("Enter a valid Microsoft Entra tenant ID.")
      if (customers.some(customer => customer.tenantId.toLowerCase() === body.tenantId.toLowerCase())) return error("This tenant is already registered. Select the existing customer.", 409)
      const customer: CustomerListItem = {
        id: `cust-preview-${customers.length + 1}`, name: body.name, tenantId: body.tenantId,
        status: "active", userCount: 0,
        allowedModules: ["autopilot", ...(body.licenseBilling ? ["costs"] : []), ...(body.azureBilling ? ["azure-costs"] : [])], autopilotPartnerCenterSyncEnabled: false,
        autopilotPartnerCenterDeviceCount: 0, autopilotPartnerCenterSyncEligibleDeviceCount: 0,
        licensesSyncEnabled: false, licensesCommerceMode: "view_only",
      }
      customers.push(customer)
      users[customer.id] = []
      return Response.json(customer, { status: 201 })
    }
    if (path === "/api/v1/admin/licenses/export") return new Response("Product,Status\nExample plan,Active\n", { headers: { "Content-Type": "text/csv" } })
    const match = path.match(/^\/api\/(?:v1\/)?admin\/customers\/([^/]+)(.*)$/)
    const customer = customers.find(entry => entry.id === match?.[1])
    if (!customer || !match) return error("No customer is available for this preview action.", 404)
    const suffix = match[2]
    if (suffix === "/licenses/actions/export") return new Response("Request,Status\nExample order,Approved\n", { headers: { "Content-Type": "text/csv" } })
    if (suffix === "/end-service/confirmation" && method === "POST") {
      const current = confirmations.get(customer.id) ?? []
      const previous = current.find(row => row.step === body.step)
      if (!externalSteps.some(([step]) => step === body.step) || typeof body.confirmed !== "boolean") return error("Choose a step.")
      if ((previous?.revision ?? null) !== body.revision) return error("Refresh the checks.", 409)
      const next = { step: body.step, confirmed: body.confirmed, revision: crypto.randomUUID(), by: "Robin Admin", at: new Date().toISOString() }
      confirmations.set(customer.id, [...current.filter(row => row !== previous), next])
      return Response.json(next)
    }
    if (suffix === "/end-service") {
      const first = customer.id === customers[0]?.id
      const checkedAt = "2026-04-20T18:00:00Z"
      return Response.json({
        checkedAt, customer: { ...customer, accountingLinked: first, accessHold: false, portalSignInEnabled: first },
        requests: { waiting: first ? 2 : 0, approved: first ? 1 : 0, other: 0 }, changes: first ? 1 : 0, quotations: 0,
        operations: { running: first ? 1 : 0, unknown: 0 }, devices: { syncedAt: customer.autopilotPartnerCenterLastSyncedAt },
        subscriptions: { current: first, uncertain: 0, active: first ? [
          { name: "Microsoft 365 Business Premium", commitmentEndAt: "2026-05-09T23:59:59Z" },
          { name: "Microsoft 365 E3", commitmentEndAt: "2026-05-15T23:59:59Z" },
        ] : [] },
        people: { approved: first ? 1 : 0, pending: first ? 2 : 0 },
        webhooks: { dedicated: first ? 1 : 0, shared: 1 }, credentials: { dedicated: 0, shared: 1 },
        flytimp: software.get(customer.id)?.linked ?? false, invoices: first ? 3 : 0,
        azureCostMonths: first ? 2 : 0, confirmations: confirmations.get(customer.id) ?? [],
      } satisfies EndServiceReport)
    }
    if (suffix.startsWith("/flytimp")) {
      const link = software.get(customer.id) ?? connection(customer, "not_configured")
      if (suffix === "/flytimp/test") return Response.json({ flytimpCustomerId: customer.id, flytimpCustomerName: customer.name, tenantId: customer.tenantId })
      if (method === "DELETE") Object.assign(link, connection(customer, "not_configured"))
      else if (suffix === "/flytimp/visibility") link.showToCustomer = body.showToCustomer
      else if (method === "PUT") Object.assign(link, connection(customer, "ready"), {
        showToCustomer: link.baseUrl === body.baseUrl && link.showToCustomer, baseUrl: body.baseUrl, credentialExpiresAt: body.credentialExpiresAt,
      })
      else if (method === "POST") Object.assign(link, { ready: true, state: "ready", readyReason: null, userErrorReason: null })
      software.set(customer.id, link)
      return method === "DELETE" ? Response.json({ message: "Revoke the credential in FLYTIMP too." }) : Response.json(withVisibility(link))
    }
    if (!suffix && method === "GET") return Response.json({ customer, users: users[customer.id] || [] })
    if (!suffix && method === "PATCH" && typeof body.enabled === "boolean") {
      customer.autopilotPartnerCenterSyncEnabled = body.enabled
      return Response.json(customer)
    }
    if ((suffix === "/suspend" || suffix === "/reactivate") && method === "POST") {
      if (suffix === "/reactivate" && customer.status === "suspended") confirmations.delete(customer.id)
      customer.status = suffix === "/suspend" ? "suspended" : "active"
      return Response.json(customer)
    }
    if (suffix === "/modules" && method === "PATCH" && Array.isArray(body.allowedModules)) {
      if (body.originalAllowedModules && JSON.stringify([...body.originalAllowedModules].sort()) !== JSON.stringify([...customer.allowedModules].sort()))
        return error("Permissions changed. Refresh this customer.", 409)
      customer.allowedModules = body.allowedModules
      return Response.json(customer)
    }
    if (suffix === "/licenses" && method === "PATCH") {
      if (typeof body.syncEnabled === "boolean") customer.licensesSyncEnabled = body.syncEnabled
      if (typeof body.commerceMode === "string") customer.licensesCommerceMode = body.commerceMode
      return Response.json(customer)
    }
    if (suffix === "/licenses/sync/run" && method === "POST") {
      customer.licensesLastSyncSuccessAt = new Date().toISOString()
      customer.licensesLastSyncStatus = "success"
      return Response.json({ outcome: "synced", totalSubscriptions: 6, azurePlanCount: 1 })
    }
    if (suffix === "/autopilot-partner-center-sync/run" && method === "POST") {
      customer.autopilotPartnerCenterLastSyncedAt = new Date().toISOString()
      return Response.json({
        customerId: customer.id, trigger: "manual", deviceGroupCount: 2,
        syncedDeviceCount: customer.autopilotPartnerCenterDeviceCount, removedDeviceCount: 0,
        syncEligibleDeviceCount: customer.autopilotPartnerCenterSyncEligibleDeviceCount,
        completedAt: customer.autopilotPartnerCenterLastSyncedAt,
      })
    }
    const userId = suffix.match(/^\/users\/([^/]+)\/role$/)?.[1]
    if (userId && method === "POST") {
      const user = users[customer.id]?.find(entry => entry.userId === userId)
      if (!user) return error("This user is not provisioned for the selected customer.", 404)
      if (!Object.hasOwn(CUSTOMER_ROLES, String(body.role))) return error("Choose a supported customer role.")
      user.role = body.role
      return Response.json(user)
    }
    return error("This preview action is unavailable.", 404)
  }
}
