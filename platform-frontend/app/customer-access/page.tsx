import { notFound, redirect } from "next/navigation"
import CustomerAccessView from "@/components/CustomerAccessView"
import { customerApp, customerStatus } from "@/lib/customer-auth"
import { safeAuth } from "@/lib/auth"

export const dynamic = "force-dynamic"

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
  const status = await customerStatus(session.accessToken, "GET")
  if (status === "denied" || status === "mfa") return <CustomerAccessView state={status === "denied" ? "refused" : "mfa"} />
  // The portal already tried /api/me. A disagreement must never bounce back automatically.
  return <CustomerAccessView state={status === "approved" ? "failed" : status} account={account} />
}
