import { notFound, redirect } from "next/navigation"
import CustomerAccessView from "@/components/CustomerAccessView"
import { customerApp, customerStatus } from "@/lib/customer-auth"
import { safeAuth } from "@/lib/auth"

export const dynamic = "force-dynamic"
export const metadata = { title: "Customer access" }

// Read the optional display reason from the same response, without changing sign-in decisions.
async function blockedStatus(accessToken: string) {
  let reason: unknown
  const status = await customerStatus(accessToken, "GET", async (input, init) => {
    const response = await fetch(input, init)
    if (response.ok) reason = (await response.clone().json().catch(() => null))?.reason
    return response
  })
  if (status === "refused" && (reason === "person_suspended" || reason === "organisation_suspended" || reason === "recovery_hold"))
    return reason
  return status
}

export default async function CustomerAccess({ searchParams }: { searchParams: Promise<{ error?: string }> }) {
  if (!await customerApp()) notFound()
  const { error } = await searchParams
  if (error && error !== "check") {
    const state = error === "denied" ? "refused" : error === "mfa" || error === "consent" || error === "account" ? error : "failed"
    return <CustomerAccessView state={state} />
  }
  const session = await safeAuth()
  const account = session?.kind === "customer" ? session.user : undefined
  if (error) return <CustomerAccessView state="failed" account={account} />
  if (!account || !session?.accessToken) redirect("/login")
  const status = await blockedStatus(session.accessToken)
  if (status === "denied" || status === "mfa") return <CustomerAccessView state={status === "denied" ? "refused" : "mfa"} />
  // The portal already tried /api/me. A disagreement must never bounce back automatically.
  return <CustomerAccessView state={status === "approved" ? "failed" : status} account={account} />
}
